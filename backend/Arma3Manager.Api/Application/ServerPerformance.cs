using System.Globalization;
using System.Text.RegularExpressions;

namespace Arma3Manager.Api.Application;

/// <summary>One "Server load" report printed by the Arma 3 #monitor / #monitords admin command.</summary>
public sealed record ServerLoadReading(
    double Fps,
    int? MemoryMb,
    double? OutKbps,
    double? InKbps,
    int? Players,
    DateTimeOffset SampledAt,
    string Source);

/// <summary>What the dashboard shows about the game server's simulation rate.</summary>
public sealed record ServerPerformanceSnapshot(
    string State,
    double? Fps,
    double? MinFps,
    double? AvgFps,
    int? MemoryMb,
    int? Players,
    double? OutKbps,
    double? InKbps,
    DateTimeOffset? SampledAt,
    string? Source,
    string? Message,
    int IntervalSeconds,
    int WindowSeconds);

/// <summary>
/// Parses the report line of #monitor / #monitords, for example
/// "Server load: FPS 47, memory used: 312 MB, out: 1024 Kbps, in: 140 Kbps, NG:0, G:345, BE-NG:0, BE-G:0, Players: 3 (L:0, R:0, B:0, G:3, D:0)".
/// Only FPS is required; every other field is optional, so a shorter variant (as BattlEye RCon may send) still parses.
/// </summary>
public static class ServerLoadParser
{
    static readonly Regex Fps = new(@"\bFPS\s*[:=]?\s*(?<value>\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Memory = new(@"memory\s+used\s*[:=]?\s*(?<value>\d+)\s*MB", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Out = new(@"\bout\s*:\s*(?<value>\d+(?:\.\d+)?)\s*Kbps", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex In = new(@"\bin\s*:\s*(?<value>\d+(?:\.\d+)?)\s*Kbps", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex Players = new(@"\bPlayers\s*[:=]?\s*(?<value>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool TryParse(string? line, string source, DateTimeOffset at, out ServerLoadReading reading)
    {
        reading = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        // "Server load" is the documented prefix. The memory clause is accepted as the anchor too, so a reworded
        // prefix still parses, but a random line that merely mentions FPS (a mod's log, -limitFPS echo) does not.
        var anchored = line.Contains("Server load", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("memory used", StringComparison.OrdinalIgnoreCase);
        if (!anchored) return false;
        var fps = Fps.Match(line);
        if (!fps.Success || !double.TryParse(fps.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return false;
        if (value is < 0 or > 1000) return false;
        reading = new(value, Int(Memory), Number(Out), Number(In), Int(Players), at, source);
        return true;

        int? Int(Regex regex) => regex.Match(line) is { Success: true } match && int.TryParse(match.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        double? Number(Regex regex) => regex.Match(line) is { Success: true } match && double.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}

/// <summary>
/// Keeps the latest server FPS. Arma 3 only reports it through the #monitords admin command, which prints a
/// "Server load" line every N seconds to the server console and, since 2.22, to BattlEye RCon. While the server
/// runs with BattlEye, this service turns #monitords on over RCon and reads the reports from both channels. The
/// console copies are kept out of the live log (they would push real messages out of its 5,000-line buffer);
/// the game still writes them to the RPT file.
/// </summary>
public sealed class ServerPerformanceMonitor : BackgroundService
{
    public const int IntervalSeconds = 10;
    public const int WindowSeconds = 300;
    static readonly TimeSpan Stale = TimeSpan.FromSeconds(IntervalSeconds * 3);
    static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(60);
    const int MaxRequestsWithoutData = 5;

    readonly ILogger<ServerPerformanceMonitor> logger;
    readonly BattlEyeRconClient rcon;
    readonly PlayerActivityService activity;
    readonly LogHub logHub;
    readonly TimeProvider clock;
    readonly Func<string?> currentRun;
    readonly object gate = new();
    readonly Queue<ServerLoadReading> window = new();
    ServerLoadReading? latest;
    string? runId;
    DateTimeOffset? lastRequestAt;
    int requestsWithoutData;
    string? requestError;

    public ServerPerformanceMonitor(ILogger<ServerPerformanceMonitor> logger, RuntimeState runtime, BattlEyeRconClient rcon,
        PlayerActivityService activity, LogHub logHub, TimeProvider? clock = null, Func<string?>? runSource = null)
    {
        this.logger = logger;
        this.rcon = rcon;
        this.activity = activity;
        this.logHub = logHub;
        this.clock = clock ?? TimeProvider.System;
        // The id of the run in progress, or null when the game server is not running (tests substitute it).
        currentRun = runSource ?? (() => runtime.IsRunning ? runtime.RunId : null);
        logHub.Intercept = InterceptConsoleLine;
        rcon.ServerMessageReceived += OnRconMessage;
    }

    /// <summary>Latest FPS if it is recent enough to describe the server now; used by the session history.</summary>
    public double? CurrentFps
    {
        get
        {
            lock (gate) return latest is not null && clock.GetUtcNow() - latest.SampledAt <= Stale ? latest.Fps : null;
        }
    }

    public ServerPerformanceSnapshot Snapshot()
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            Trim(now);
            var fresh = latest is not null && now - latest.SampledAt <= Stale;
            var (state, message) = Describe(fresh);
            var values = window.Select(reading => reading.Fps).ToArray();
            return new(state, latest?.Fps, values.Length == 0 ? null : values.Min(), values.Length == 0 ? null : Math.Round(values.Average(), 1),
                latest?.MemoryMb, latest?.Players, latest?.OutKbps, latest?.InKbps, latest?.SampledAt, latest?.Source, message,
                IntervalSeconds, WindowSeconds);
        }
    }

    (string State, string? Message) Describe(bool fresh)
    {
        if (currentRun() is null) return ("stopped", "The game server is not running.");
        if (fresh) return ("ok", null);
        if (latest is not null) return ("stale", $"No report for {(int)(clock.GetUtcNow() - latest.SampledAt).TotalSeconds}s. The server may be frozen or loading a mission.");
        if (!activity.BattleEyeEnabled) return ("unavailable", "Server FPS needs BattlEye: the panel turns #monitords on over BattlEye RCon.");
        if (!rcon.IsConfigured) return ("unavailable", "Server FPS needs RCon: set server.rcon_password in manager.secrets.toml.");
        if (requestsWithoutData >= MaxRequestsWithoutData)
            return ("unavailable", "Asked the server for #monitords several times but got no report. Check the RPT for \"Server load\" lines.");
        if (requestError is not null) return ("waiting", $"Waiting for RCon: {requestError}");
        return ("waiting", "Waiting for the first report from the server.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await TickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning(exception, "Server FPS monitor tick failed"); }
        }
    }

    /// <summary>One polling step; public so tests can drive it without waiting on the timer.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var run = currentRun();
        bool ask;
        lock (gate)
        {
            if (run != runId)
            {
                runId = run;
                latest = null;
                window.Clear();
                lastRequestAt = null;
                requestsWithoutData = 0;
                requestError = null;
            }
            var now = clock.GetUtcNow();
            var fresh = latest is not null && now - latest.SampledAt <= Stale;
            ask = run is not null && !fresh && requestsWithoutData < MaxRequestsWithoutData &&
                (lastRequestAt is null || now - lastRequestAt >= RetryEvery);
        }
        // PlayerActivityService owns the RCon connection (it connects while the server runs with BattlEye and
        // disconnects when it stops); asking only while it is connected keeps the two from fighting over it.
        if (!ask || !activity.BattleEyeEnabled || !rcon.IsConfigured || !rcon.IsConnected) return;

        lock (gate)
        {
            lastRequestAt = clock.GetUtcNow();
            requestsWithoutData++;
        }
        try
        {
            var response = await rcon.SendCommandAsync($"#monitords {IntervalSeconds}", ct);
            lock (gate) requestError = null;
            foreach (var line in response.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                Record(line, "rcon");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            lock (gate) requestError = exception.Message;
        }
    }

    /// <summary>Reads a report line; returns true if it was one.</summary>
    public bool Record(string line, string source)
    {
        if (!ServerLoadParser.TryParse(line, source, clock.GetUtcNow(), out var reading)) return false;
        lock (gate)
        {
            latest = reading;
            requestsWithoutData = 0;
            requestError = null;
            // The same report reaches us twice (process stdout and the RPT tail, sometimes RCon as well); keep one
            // per half interval so the minimum and average are not weighted by how many channels delivered it.
            var last = window.Count == 0 ? null : window.Last();
            if (last is null || reading.SampledAt - last.SampledAt >= TimeSpan.FromSeconds(IntervalSeconds / 2.0)) window.Enqueue(reading);
            Trim(reading.SampledAt);
        }
        return true;
    }

    void Trim(DateTimeOffset now)
    {
        while (window.Count > 0 && now - window.Peek().SampledAt > TimeSpan.FromSeconds(WindowSeconds)) window.Dequeue();
    }

    bool InterceptConsoleLine(string type, string data, string source) =>
        source == "arma" && type is "stdout" or "rpt" && Record(data, "console");

    void OnRconMessage(string text) => Record(text, "rcon");

    public override void Dispose()
    {
        if (logHub.Intercept == InterceptConsoleLine) logHub.Intercept = null;
        rcon.ServerMessageReceived -= OnRconMessage;
        base.Dispose();
    }
}
