using System.Text.Json;
using Arma3Manager.Api.Application;
using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Contracts;
using Arma3Manager.Api.Domain;
using Arma3Manager.Api.Infrastructure;
using Arma3Manager.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arma3Manager.Api.Tests;

public sealed class ServerPerformanceTests
{
    const string FullReport = "Server load: FPS 47, memory used: 1312 MB, out: 1024 Kbps, in: 140 Kbps, NG:0, G:345, BE-NG:0, BE-G:0, Players: 3 (L:0, R:0, B:0, G:3, D:0)";

    // ── Parser ────────────────────────────────────────────────────────────────

    [Fact]
    public void ParsesTheMonitorReportWithEveryField()
    {
        var at = DateTimeOffset.UtcNow;
        Assert.True(ServerLoadParser.TryParse(" 9:41:07 " + FullReport, "console", at, out var reading));
        Assert.Equal(47, reading.Fps);
        Assert.Equal(1312, reading.MemoryMb);
        Assert.Equal(1024, reading.OutKbps);
        Assert.Equal(140, reading.InKbps);
        Assert.Equal(3, reading.Players);
        Assert.Equal("console", reading.Source);
        Assert.Equal(at, reading.SampledAt);
    }

    [Fact]
    public void ParsesAShorterVariantWithDecimalFps()
    {
        Assert.True(ServerLoadParser.TryParse("Server load: FPS: 12.5", "rcon", DateTimeOffset.UtcNow, out var reading));
        Assert.Equal(12.5, reading.Fps);
        Assert.Null(reading.MemoryMb);
        Assert.Null(reading.Players);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Command line: -limitFPS=120 -autoInit")]
    [InlineData("[ACE] Average FPS 45 over the last minute")]
    [InlineData("Server load: memory only")]
    [InlineData("Server load: FPS 5000")]
    public void IgnoresLinesThatAreNotAReport(string line)
    {
        Assert.False(ServerLoadParser.TryParse(line, "console", DateTimeOffset.UtcNow, out _));
    }

    // ── Monitor ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReportsAreHiddenFromTheLiveLogAndShownAsFps()
    {
        await using var fixture = await Fixture.CreateAsync(run: "run-1");
        fixture.Hub.Push("stdout", "Mission read.", "arma", "run-1");
        fixture.Hub.Push("stdout", FullReport, "arma", "run-1");
        fixture.Hub.Push("rpt", " 9:41:07 " + FullReport, "arma", "run-1");
        fixture.Hub.Push("stdout", FullReport, "manager");

        var lines = fixture.Hub.Snapshot().Select(entry => entry.Data).ToArray();
        Assert.Contains("Mission read.", lines);
        Assert.DoesNotContain(lines, line => line.Contains("Server load") && line != FullReport);
        Assert.Single(lines, line => line == FullReport); // only the manager copy stays: it is not game output

        var snapshot = fixture.Monitor.Snapshot();
        Assert.Equal("ok", snapshot.State);
        Assert.Equal(47, snapshot.Fps);
        Assert.Equal(3, snapshot.Players);
        Assert.Equal(1312, snapshot.MemoryMb);
        Assert.Equal("console", snapshot.Source);
        Assert.Equal(47, fixture.Monitor.CurrentFps);
    }

    [Fact]
    public async Task WindowKeepsOneReportPerIntervalAndTracksMinimumAndAverage()
    {
        await using var fixture = await Fixture.CreateAsync(run: "run-1");
        fixture.Monitor.Record("Server load: FPS 50", "console");
        fixture.Monitor.Record("Server load: FPS 2", "console"); // the same report through another channel
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        fixture.Monitor.Record("Server load: FPS 20", "console");
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        fixture.Monitor.Record("Server load: FPS 41", "console");

        var snapshot = fixture.Monitor.Snapshot();
        Assert.Equal(41, snapshot.Fps);
        Assert.Equal(20, snapshot.MinFps);
        Assert.Equal(37, snapshot.AvgFps);

        fixture.Clock.Advance(TimeSpan.FromSeconds(ServerPerformanceMonitor.WindowSeconds + 1));
        Assert.Null(fixture.Monitor.Snapshot().MinFps);
    }

    [Fact]
    public async Task OldReportsTurnStaleAndStopCountingAsCurrent()
    {
        await using var fixture = await Fixture.CreateAsync(run: "run-1");
        fixture.Monitor.Record(FullReport, "rcon");
        fixture.Clock.Advance(TimeSpan.FromSeconds(ServerPerformanceMonitor.IntervalSeconds * 3 + 1));

        var snapshot = fixture.Monitor.Snapshot();
        Assert.Equal("stale", snapshot.State);
        Assert.Equal(47, snapshot.Fps);
        Assert.Null(fixture.Monitor.CurrentFps);
    }

    [Fact]
    public async Task ANewRunForgetsThePreviousRunsReports()
    {
        await using var fixture = await Fixture.CreateAsync(run: "run-1");
        await fixture.Monitor.TickAsync(CancellationToken.None);
        fixture.Monitor.Record(FullReport, "console");
        fixture.Run = "run-2";
        await fixture.Monitor.TickAsync(CancellationToken.None);

        var snapshot = fixture.Monitor.Snapshot();
        Assert.Null(snapshot.Fps);
        Assert.Equal("unavailable", snapshot.State); // BattlEye is off in the fixture, so nothing will ask for reports
    }

    [Fact]
    public async Task StoppedServerSaysSo()
    {
        await using var fixture = await Fixture.CreateAsync(run: null);
        var snapshot = fixture.Monitor.Snapshot();
        Assert.Equal("stopped", snapshot.State);
        Assert.Null(snapshot.Fps);
    }

    [Fact]
    public async Task WithoutBattlEyeTheMonitorExplainsWhyThereIsNoData()
    {
        await using var fixture = await Fixture.CreateAsync(run: "run-1");
        await fixture.Monitor.TickAsync(CancellationToken.None);
        var snapshot = fixture.Monitor.Snapshot();
        Assert.Equal("unavailable", snapshot.State);
        Assert.Contains("BattlEye", snapshot.Message);
    }

    // ── History ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task SessionHistoryStoresServerFpsAndSummarisesIt()
    {
        using var directory = new TemporaryDirectory();
        var store = new SqliteStore(Path.Combine(directory.Path, "manager.sqlite3"));
        try
        {
            await store.InitAsync();
            var started = DateTimeOffset.UtcNow.AddMinutes(-2);
            await store.StartServerSessionAsync(new ServerRunStarted("fps-run", started, 7));
            await store.InsertMetricsSampleAsync(new MetricsSample("fps-run", started.AddSeconds(5), 10, 8, 1_000, 20, 80, 4, 0, 48));
            await store.InsertMetricsSampleAsync(new MetricsSample("fps-run", started.AddSeconds(10), 10, 8, 1_000, 20, 80, 4, 0, 22));
            await store.InsertMetricsSampleAsync(new MetricsSample("fps-run", started.AddSeconds(15), 10, 8, 1_000, 20, 80, 4, 0));

            var detail = await store.GetMetricsSessionDetailAsync("fps-run");
            Assert.NotNull(detail);
            Assert.Equal(new double?[] { 48, 22, null }, detail.Samples.Select(sample => sample.ServerFps));
            Assert.Equal(35, detail.Session.AvgServerFps);
            Assert.Equal(22, detail.Session.MinServerFps);

            var listed = Assert.Single(await store.GetMetricsSessionsAsync(null));
            Assert.Equal(35, listed.AvgServerFps);
            Assert.Equal(22, listed.MinServerFps);

            var csv = MetricsCsv.Create(detail.Samples);
            Assert.EndsWith(",active_headless_clients,server_fps", csv.Split('\n')[0].TrimEnd('\r'));
            Assert.Contains(",4,0,48", csv);
            Assert.Contains(",4,0,", csv.Split('\n')[3]);
        }
        finally { SqliteConnection.ClearAllPools(); }
    }

    // ── Idle FPS and CPU affinity ─────────────────────────────────────────────

    [Fact]
    public void AffinityMasksBecomeStartupArguments()
    {
        var settings = Settings() with { CpuAffinity = "0xF0", CpuMainThreadAffinity = "0x10", ExtraParams = "-autoInit" };
        var normalized = settings.Normalized(Paths(), Config());
        var args = CommandBuilder.Args(Paths(), normalized, []).ToArray();

        Assert.Contains("-cpuAffinity=0xf0", args);
        Assert.Contains("-cpuMainThreadAffinity=0x10", args);
        Assert.True(Array.IndexOf(args, "-cpuAffinity=0xf0") < Array.IndexOf(args, "-autoInit"));
        Assert.DoesNotContain(CommandBuilder.Args(Paths(), Settings(), []), arg => arg.StartsWith("-cpu", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("0xff", "0xff")]
    [InlineData(" 0X00F0 ", "0xf0")]
    [InlineData("", "")]
    [InlineData("255", "255")]
    public void MasksAreNormalized(string input, string expected) => Assert.Equal(expected, CpuMask.Normalize(input));

    [Fact]
    public void ValidSettingsPass()
    {
        Assert.Null(StartupSettingsValidator.Validate(Settings(), [0, 1, 2, 3]));
        Assert.Null(StartupSettingsValidator.Validate(Settings() with { IdleFpsLimit = 10, CpuAffinity = "0xe", CpuMainThreadAffinity = "0x2" }, [0, 1, 2, 3]));
    }

    [Theory]
    [InlineData(4, "", "", "", "Idle FPS")]
    [InlineData(1001, "", "", "", "Idle FPS")]
    [InlineData(null, "255", "", "", "hex mask")]
    [InlineData(null, "0x0", "", "", "hex mask")]
    [InlineData(null, "", "core2", "", "hex mask")]
    [InlineData(null, "0x30", "", "", "core 4, 5")]
    [InlineData(null, "0x3", "0x4", "", "must be one of the cores")]
    [InlineData(null, "0x3", "", "-autoInit -cpuAffinity=0xf", "Remove -cpuAffinity")]
    [InlineData(null, "", "0x1", "-cpuMainThreadAffinity=0x2", "Remove -cpuMainThreadAffinity")]
    public void InvalidSettingsAreRejectedWithAReason(int? idle, string affinity, string main, string extra, string expected)
    {
        var error = StartupSettingsValidator.Validate(Settings() with { IdleFpsLimit = idle, CpuAffinity = affinity, CpuMainThreadAffinity = main, ExtraParams = extra }, [0, 1, 2, 3]);
        Assert.NotNull(error);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void SettingsSavedBeforeTheseFieldsExistStillLoad()
    {
        var json = JsonSerializer.Serialize(Settings(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);
        var legacy = "{" + string.Join(",", document.RootElement.EnumerateObject()
            .Where(property => property.Name is not ("idleFpsLimit" or "cpuAffinity" or "cpuMainThreadAffinity"))
            .Select(property => $"\"{property.Name}\":{property.Value.GetRawText()}")) + "}";

        var loaded = JsonSerializer.Deserialize<StartupSettings>(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(loaded.IdleFpsLimit);
        Assert.Equal("", loaded.CpuAffinity);
        Assert.Equal("", loaded.CpuMainThreadAffinity);
    }

    [Fact]
    public async Task IdleFpsLimitIsWrittenToServerCfgAndRemovedWhenCleared()
    {
        using var directory = new TemporaryDirectory();
        var cfg = Path.Combine(directory.Path, "server.cfg");
        await File.WriteAllTextAsync(cfg, "hostname = \"Test\";\nidleFPSLimit = 30; // old value\nmaxPlayers = 20;\n");
        var settings = Settings() with { ServerCfg = cfg };

        Assert.Equal(30, await ServerCfgWriter.ReadIntegerAsync(cfg, ServerCfgWriter.IdleFpsLimitKey));

        // A start with the field empty must keep a value someone typed into server.cfg.
        await ServerCfgWriter.ApplyAsync(settings with { IdleFpsLimit = null });
        Assert.Equal(30, await ServerCfgWriter.ReadIntegerAsync(cfg, ServerCfgWriter.IdleFpsLimitKey));

        await ServerCfgWriter.ApplyAsync(settings with { IdleFpsLimit = 10 });
        var text = await File.ReadAllTextAsync(cfg);
        Assert.Contains("idleFPSLimit = 10;", text);
        Assert.Equal(10, await ServerCfgWriter.ReadIntegerAsync(cfg, ServerCfgWriter.IdleFpsLimitKey));

        await ServerCfgWriter.RemoveIntegerAsync(cfg, ServerCfgWriter.IdleFpsLimitKey);
        text = await File.ReadAllTextAsync(cfg);
        Assert.DoesNotContain("idleFPSLimit", text);
        Assert.Contains("hostname = \"Test\";\nmaxPlayers = 40;", text); // the line is gone without leaving a blank one
        Assert.Null(await ServerCfgWriter.ReadIntegerAsync(cfg, ServerCfgWriter.IdleFpsLimitKey));
    }

    [Fact]
    public async Task IdleFpsLimitIsAddedWhenServerCfgHasNone()
    {
        using var directory = new TemporaryDirectory();
        var cfg = Path.Combine(directory.Path, "server.cfg");
        await File.WriteAllTextAsync(cfg, "hostname = \"Test\";\n");

        await ServerCfgWriter.ApplyAsync(Settings() with { ServerCfg = cfg, IdleFpsLimit = 15 });

        Assert.Equal(15, await ServerCfgWriter.ReadIntegerAsync(cfg, ServerCfgWriter.IdleFpsLimitKey));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    static ServerPaths Paths()
    {
        var root = Path.Combine(Path.GetTempPath(), "a3mgr-perf");
        return new(root, Path.Combine(root, "arma3server_x64"), Path.Combine(root, "steamcmd.sh"), Path.Combine(root, "config"),
            Path.Combine(root, "profiles"), Path.Combine(root, "mpmissions"), Path.Combine(root, "keys"), Path.Combine(root, "workshop"), root);
    }

    static StartupSettings Settings() => new(
        "arma3server_x64", "0.0.0.0", 2302, Paths().ProfilesDir, Path.Combine(Paths().ConfigDir, "server.cfg"),
        Path.Combine(Paths().ConfigDir, "basic.cfg"), "", 40, "", false, false, false, false, false, "", "", [], 0, "");

    static AppConfig? config;
    static AppConfig Config()
    {
        if (config is not null) return config;
        var directory = Directory.CreateTempSubdirectory("a3mgr-perf-config").FullName;
        var file = Path.Combine(directory, "manager.toml");
        File.WriteAllText(file, "[web]\npassword=\"secure-password\"\nsession_secret=\"01234567890123456789012345678901\"\n" +
            $"[server]\narma3_dir=\"{directory.Replace("\\", "/")}\"\n");
        return config = AppConfig.LoadFiles(file);
    }

    sealed class Fixture : IAsyncDisposable
    {
        public required LogHub Hub { get; init; }
        public required ManualClock Clock { get; init; }
        public required ServerPerformanceMonitor Monitor { get; init; }
        public required BattlEyeRconClient Rcon { get; init; }
        public required PlayerActivityService Activity { get; init; }
        public required TemporaryDirectory Directory { get; init; }
        public string? Run { get; set; }

        public static async Task<Fixture> CreateAsync(string? run)
        {
            var directory = new TemporaryDirectory();
            var file = Path.Combine(directory.Path, "manager.toml");
            await File.WriteAllTextAsync(file, "[web]\npassword=\"secure-password\"\nsession_secret=\"01234567890123456789012345678901\"\n" +
                $"[server]\narma3_dir=\"{directory.Path.Replace("\\", "/")}\"\nrcon_port=2301\nrcon_password=\"rcon-secret\"\n");
            var appConfig = AppConfig.LoadFiles(file);
            var hub = new LogHub();
            var runtime = new RuntimeState(hub);
            var store = new SqliteStore(Path.Combine(directory.Path, "manager.sqlite3"));
            var rcon = new BattlEyeRconClient(appConfig);
            var activity = new PlayerActivityService(NullLogger<PlayerActivityService>.Instance, appConfig, runtime, hub, rcon, store);
            activity.ConfigureForRun(false);
            var clock = new ManualClock();
            Fixture? fixture = null;
            var monitor = new ServerPerformanceMonitor(NullLogger<ServerPerformanceMonitor>.Instance, runtime, rcon, activity, hub, clock, () => fixture!.Run);
            fixture = new Fixture { Hub = hub, Clock = clock, Monitor = monitor, Rcon = rcon, Activity = activity, Directory = directory, Run = run };
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            Monitor.Dispose();
            Activity.Dispose();
            await Rcon.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Dispose();
        }
    }

    sealed class ManualClock : TimeProvider
    {
        DateTimeOffset now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Directory.CreateTempSubdirectory("a3mgr-perf-").FullName;
        public void Dispose()
        {
            try { System.IO.Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
