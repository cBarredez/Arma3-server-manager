using System.Diagnostics;
using Arma3Manager.Api.Application;
using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Contracts;
using Arma3Manager.Api.Endpoints;
using Arma3Manager.Api.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Arma3Manager.Api.Tests;

/// <summary>
/// Install / uninstall lifecycle of mods: path matching, concurrent table writes, explicit sync, safe removal,
/// shared modlist mods, the download job registry and the pre-start update rule.
/// </summary>
public sealed class ModLifecycleTests
{
    // ── 1. Path matching ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void PathMatchingUsesWholeSegments()
    {
        var root = Path.Combine(Path.GetTempPath(), "a3mgr-paths", "arma3");
        Assert.False(PathGuard.IsSameOrInside(Path.Combine(root, "@123456"), Path.Combine(root, "@12")));
        Assert.True(PathGuard.IsSameOrInside(Path.Combine(root, "@12"), Path.Combine(root, "@12")));
        Assert.True(PathGuard.IsSameOrInside(Path.Combine(root, "@12", "addons", "a.pbo"), Path.Combine(root, "@12")));
        Assert.False(PathGuard.IsSameOrInside(Path.Combine(root, "@12"), Path.Combine(root, "@12", "addons", "a.pbo")));
    }

    [Fact]
    public async Task DeletingAPathOnlyForgetsModsAtOrBelowIt()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        var short12 = fixture.ArmaPath("@12");
        var long123456 = fixture.ArmaPath("@123456");
        await store.UpsertModAsync(new("a", "Short", short12, true, null));
        await store.UpsertModAsync(new("b", "Long", long123456, true, "123456"));

        // Deleting one file inside a mod must not forget the mod.
        Assert.Equal(0, await store.RemoveModsForDeletedPathAsync(Path.Combine(long123456, "addons", "x.pbo")));
        // Deleting "@12" must not forget "@123456".
        Assert.Equal(1, await store.RemoveModsForDeletedPathAsync(short12));

        var remaining = Assert.Single(await store.GetModsAsync());
        Assert.Equal("123456", remaining.WorkshopId);
        Assert.Equal(1, await store.RemoveModsForDeletedPathAsync(long123456));
        Assert.Empty(await store.GetModsAsync());
    }

    // ── 2. Concurrent writes ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ConcurrentWritesNeverLoseRows()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        await store.UpsertModAsync(new("seed", "Seed", fixture.ArmaPath("@seed"), true, "1"));

        var writes = Enumerable.Range(100, 40).Select(id => Task.Run(() =>
            store.UpsertModAsync(new($"m{id}", $"Mod {id}", fixture.ArmaPath($"@{id}"), true, id.ToString()))));
        var toggles = Enumerable.Range(0, 40).Select(index => Task.Run(() => store.SetModActiveAsync("seed", index % 2 == 0)));
        var deletes = Enumerable.Range(0, 10).Select(_ => Task.Run(() => store.DeleteModAsync("does-not-exist")));
        await Task.WhenAll(writes.Concat<Task>(toggles).Concat(deletes));

        var mods = await store.GetModsAsync();
        Assert.Equal(41, mods.Count);
        Assert.Equal(41, mods.Select(mod => mod.Id).Distinct().Count());
    }

    [Fact]
    public async Task UpsertKeepsTheRowIdOfTheSameWorkshopItem()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        await store.UpsertModAsync(new("original", "CBA", fixture.ArmaPath("@450814997"), false, "450814997"));
        await store.UpsertModAsync(new(Guid.NewGuid().ToString("n"), "CBA_A3", fixture.ArmaPath("@450814997"), true, "450814997"));

        var mod = Assert.Single(await store.GetModsAsync());
        Assert.Equal("original", mod.Id);
        Assert.Equal("CBA_A3", mod.Name);
    }

    [Fact]
    public async Task UpsertingALocalModKeepsOtherLocalMods()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        await store.UpsertModAsync(new("one", "One", fixture.ArmaPath("@one"), true, null));
        await store.UpsertModAsync(new("two", "Two", fixture.ArmaPath("@two"), true, null));
        Assert.Equal(2, (await store.GetModsAsync()).Count);
    }

    // ── 3. Reads have no side effects; sync is explicit ─────────────────────────────────────────

    [Fact]
    public async Task ReadingModsNeverPrunesOrAddsButSyncDoes()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        await store.UpsertModAsync(new("gone", "Gone", fixture.ArmaPath("@gone"), true, null));
        Directory.CreateDirectory(fixture.ArmaPath("@uploaded"));

        var read = await store.GetModsAsync();
        Assert.Equal("gone", Assert.Single(read).Id);

        var sync = await store.SyncModsAsync(fixture.Config);
        Assert.Equal(1, sync.Pruned);
        Assert.Equal(1, sync.Added);
        Assert.Equal("@uploaded", Assert.Single(await store.GetModsAsync()).Name);
    }

    [Fact]
    public async Task SyncNeverPrunesWhenTheServerFolderIsMissing()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        await store.UpsertModAsync(new("cba", "CBA", fixture.ArmaPath("@cba"), true, null));
        Directory.Delete(fixture.Config.Arma3Dir, true);

        var sync = await store.SyncModsAsync(fixture.Config);
        Assert.Equal(0, sync.Pruned);
        Assert.Single(await store.GetModsAsync());
    }

    [Fact]
    public async Task SyncRestoresTheWorkshopIdOfAnAnonymousLinkedRow()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        var source = fixture.WorkshopSource("555");
        var reference = WorkshopStorage.Reference(fixture.Config, "555");
        fixture.Link(reference, source);
        await store.UpsertModAsync(new("ghost", "@555", reference, true, null));

        var sync = await store.SyncModsAsync(fixture.Config);

        Assert.Equal(1, sync.Repaired);
        var mod = Assert.Single(await store.GetModsAsync());
        Assert.Equal("ghost", mod.Id);
        Assert.Equal("555", mod.WorkshopId);
    }

    [Fact]
    public async Task SyncRepointsAWorkshopRowWhoseLinkDisappearedInsteadOfForgettingIt()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        fixture.WorkshopSource("321");
        await store.UpsertModAsync(new("row", "Mod", WorkshopStorage.Reference(fixture.Config, "321"), true, "321"));

        var sync = await store.SyncModsAsync(fixture.Config);

        Assert.Equal(0, sync.Pruned);
        Assert.Equal("321", Assert.Single(await store.GetModsAsync()).WorkshopId);
    }

    [Fact]
    public async Task SyncRemovesADanglingLinkWhoseDownloadIsGone()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        var source = fixture.WorkshopSource("777");
        var reference = WorkshopStorage.Reference(fixture.Config, "777");
        fixture.Link(reference, source);
        Directory.Delete(source, true);
        Assert.True(WorkshopStorage.IsDanglingLink(reference));

        var sync = await store.SyncModsAsync(fixture.Config);

        Assert.Equal(1, sync.LinksFixed);
        Assert.False(WorkshopStorage.EntryExists(reference));
        Assert.Empty(await store.GetModsAsync());
    }

    // ── 4. Safe removal ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void DeleteRemovesDownloadAndLinkAndIsIdempotent()
    {
        using var fixture = new Fixture();
        var source = fixture.WorkshopSource("100", bytes: 1234);
        var reference = WorkshopStorage.Reference(fixture.Config, "100");
        fixture.Link(reference, source);

        Assert.Empty(WorkshopStorage.Delete(fixture.Config, "100"));
        Assert.False(Directory.Exists(source));
        Assert.False(WorkshopStorage.EntryExists(reference));
        Assert.Empty(WorkshopStorage.Delete(fixture.Config, "100"));
    }

    [Fact]
    public void DeleteRemovesADanglingLink()
    {
        using var fixture = new Fixture();
        var source = fixture.WorkshopSource("101");
        var reference = WorkshopStorage.Reference(fixture.Config, "101");
        fixture.Link(reference, source);
        Directory.Delete(source, true);

        Assert.Empty(WorkshopStorage.Delete(fixture.Config, "101"));
        Assert.False(WorkshopStorage.EntryExists(reference));
    }

    [Fact]
    public void DeleteRejectsAnIdThatIsNotNumeric()
    {
        using var fixture = new Fixture();
        Assert.NotEmpty(WorkshopStorage.Delete(fixture.Config, ".."));
        Assert.True(Directory.Exists(fixture.Config.Arma3Dir));
    }

    [Fact]
    public async Task RemovingAWorkshopModDeletesFilesThenTheRowAndReportsFreedBytes()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        var source = fixture.WorkshopSource("200", bytes: 4096);
        var reference = WorkshopStorage.Reference(fixture.Config, "200");
        fixture.Link(reference, source);
        await store.UpsertModAsync(new("row", "ACE", reference, true, "200"));

        var outcome = await ModRemoval.RemoveAsync(fixture.Config, store, (await store.GetModAsync("row"))!);

        Assert.True(outcome.Removed);
        Assert.Equal(4096, outcome.FreedBytes);
        Assert.Empty(await store.GetModsAsync());
        Assert.False(Directory.Exists(source));
        Assert.False(WorkshopStorage.EntryExists(reference));
    }

    [Fact]
    public async Task RemovingAnAnonymousLinkedRowAlsoDeletesTheWorkshopDownload()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        var source = fixture.WorkshopSource("201", bytes: 10);
        var reference = WorkshopStorage.Reference(fixture.Config, "201");
        fixture.Link(reference, source);
        await store.UpsertModAsync(new("ghost", "@201", reference, true, null));

        var outcome = await ModRemoval.RemoveAsync(fixture.Config, store, (await store.GetModAsync("ghost"))!);

        Assert.True(outcome.Removed);
        Assert.False(Directory.Exists(source));
        Assert.Empty(await store.GetModsAsync());
    }

    [Fact]
    public async Task AFailedRemovalKeepsTheRowAndCanBeRetried()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        var source = fixture.WorkshopSource("300", bytes: 64);
        var reference = WorkshopStorage.Reference(fixture.Config, "300");
        fixture.Link(reference, source);
        await store.UpsertModAsync(new("row", "RHS", reference, true, "300"));

        ModRemovalOutcome outcome;
        using (Fixture.BlockDeletion(source))
            outcome = await ModRemoval.RemoveAsync(fixture.Config, store, (await store.GetModAsync("row"))!);

        if (outcome.Removed) return; // running as root on Unix: deletion cannot be blocked, nothing to assert
        Assert.NotEmpty(outcome.Errors);
        Assert.NotNull(await store.GetModAsync("row"));
        Assert.True(WorkshopStorage.EntryExists(reference)); // link kept so the next sync does not forget the mod
        Assert.Equal(0, (await store.SyncModsAsync(fixture.Config)).Pruned);

        var retry = await ModRemoval.RemoveAsync(fixture.Config, store, (await store.GetModAsync("row"))!);
        Assert.True(retry.Removed);
        Assert.Empty(await store.GetModsAsync());
    }

    [Fact]
    public async Task ALocalModOutsideTheServerFolderIsNeverDeleted()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        var outside = Directory.CreateDirectory(Path.Combine(fixture.Root, "outside", "@evil")).FullName;
        await store.UpsertModAsync(new("evil", "Evil", outside, true, null));

        var outcome = await ModRemoval.RemoveAsync(fixture.Config, store, (await store.GetModAsync("evil"))!);

        Assert.False(outcome.Removed);
        Assert.True(Directory.Exists(outside));
        Assert.NotNull(await store.GetModAsync("evil"));
    }

    // ── 6. Modlists that share mods ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task DeletingAModlistWithItsModsKeepsModsAnotherModlistUses()
    {
        using var fixture = new Fixture();
        var store = await fixture.StoreAsync();
        await store.UpsertModAsync(new("m100", "Only A", fixture.ArmaPath("@100"), true, "100"));
        await store.UpsertModAsync(new("m200", "Shared", fixture.ArmaPath("@200"), true, "200"));
        await store.UpsertModAsync(new("m300", "Only B", fixture.ArmaPath("@300"), true, "300"));
        var a = await store.SaveModlistAsync(new("A", [new("Only A", "100"), new("Shared", "200")], false));
        await store.SaveModlistAsync(new("B", [new("Shared", "200"), new("Only B", "300")], false));

        var plan = await store.GetModlistRemovalPlanAsync(a.Id);

        Assert.NotNull(plan);
        Assert.Equal("100", Assert.Single(plan!.Remove).WorkshopId);
        var shared = Assert.Single(plan.KeptShared);
        Assert.Equal("200", shared.Mod.WorkshopId);
        Assert.Equal(["B"], shared.UsedBy);
        Assert.Equal(["A", "B"], (await store.GetModlistsUsingAsync("200")).Order().ToList());
    }

    // ── 7. Download jobs ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void JobRegistryIgnoresDuplicatesAndTracksStates()
    {
        var jobs = new ModJobRegistry();
        Assert.Equal(2, jobs.TryQueue([new("CBA", "1"), new("ACE", "2")], "install").Count);
        Assert.Empty(jobs.TryQueue([new("CBA again", "1")], "install"));
        Assert.True(jobs.IsBusy("1"));

        jobs.MarkDownloading(["1", "2"]);
        jobs.MarkDone(["1"]);
        jobs.MarkRetrying("2", 2, 4, "Timeout");
        Assert.Equal("retrying", jobs.Snapshot().Jobs.Single(job => job.WorkshopId == "2").State);
        jobs.MarkFailed("2", "nope");

        var snapshot = jobs.Snapshot();
        Assert.False(snapshot.Active);
        Assert.Equal("done", snapshot.Jobs.Single(job => job.WorkshopId == "1").State);
        Assert.Equal("failed", snapshot.Jobs.Single(job => job.WorkshopId == "2").State);

        // A finished item can be queued again.
        Assert.Single(jobs.TryQueue([new("CBA", "1")], "install"));
        Assert.Equal(1, jobs.ClearFinished());
        Assert.Equal("1", Assert.Single(jobs.Snapshot().Jobs).WorkshopId);
    }

    [Fact]
    public void FailActiveOnlyTouchesItemsStillInFlight()
    {
        var jobs = new ModJobRegistry();
        jobs.TryQueue([new("A", "1"), new("B", "2")], "install");
        jobs.MarkDone(["1"]);
        jobs.FailActive(["1", "2"], "crashed");
        var snapshot = jobs.Snapshot().Jobs;
        Assert.Equal("done", snapshot.Single(job => job.WorkshopId == "1").State);
        Assert.Equal("crashed", snapshot.Single(job => job.WorkshopId == "2").Message);
    }

    [Fact]
    public void AScopedTrackerOnlyReportsTheIdsItRegistered()
    {
        var jobs = new ModJobRegistry();
        jobs.TryQueue([new("Installing", "1")], "install");
        var accepted = jobs.TryQueue([new("Installing", "1"), new("Checked", "2")], "startup-check");
        var tracker = jobs.Scoped(accepted.Select(mod => mod.WorkshopId));

        tracker.MarkDownloading(["1", "2"]);
        tracker.MarkFailed("1", "should be ignored");
        tracker.MarkDone(["2"]);

        var snapshot = jobs.Snapshot().Jobs;
        var install = snapshot.Single(job => job.WorkshopId == "1");
        Assert.Equal("install", install.Source);
        Assert.Equal("queued", install.State);
        Assert.Equal("done", snapshot.Single(job => job.WorkshopId == "2").State);
    }

    [Fact]
    public void SteamCmdFailureReasonsAreParsedPerItem()
    {
        var result = new TaskRunResult(8,
        [
            "Downloading item 111 ...",
            "ERROR! Download item 111 failed (Timeout).",
            "ERROR! Download item 222 failed (No subscription).",
        ]);
        var reasons = ApiEndpoints.WorkshopFailureReasons(result);
        Assert.Equal("Timeout", reasons["111"]);
        Assert.Equal("No subscription", reasons["222"]);
        Assert.Contains("timed out", ApiEndpoints.WorkshopFailureMessage("Timeout", 4));
        Assert.Contains("can't download it", ApiEndpoints.WorkshopFailureMessage("No subscription", 4));
        Assert.Contains("Check Server Logs", ApiEndpoints.WorkshopFailureMessage(null, 4));
    }

    // ── 8. Pre-start update check ─────────────────────────────────────────────────────────────────

    [Fact]
    public void AFailedUpdateOfAnInstalledModDoesNotBlockTheStart()
    {
        using var fixture = new Fixture();
        fixture.WorkshopSource("400");

        var (notInstalled, stale) = ApiEndpoints.SplitStartupFailures(fixture.Config, [new("Installed", "400"), new("Missing", "401")]);

        Assert.Equal("400", Assert.Single(stale).WorkshopId);
        Assert.Equal("401", Assert.Single(notInstalled).WorkshopId);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────────

    sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"a3mgr-modlife-{Guid.NewGuid():N}");
            var arma = Directory.CreateDirectory(System.IO.Path.Combine(Root, "arma3")).FullName;
            var file = System.IO.Path.Combine(Root, "manager.toml");
            File.WriteAllText(file, $"[web]\npassword = \"test-panel-password\"\nsession_secret = \"01234567890123456789012345678901\"\n[server]\narma3_dir = \"{arma.Replace("\\", "/")}\"\n");
            Config = AppConfig.LoadFiles(file);
        }

        public string Root { get; }
        public AppConfig Config { get; }

        public async Task<SqliteStore> StoreAsync()
        {
            var store = new SqliteStore(System.IO.Path.Combine(Root, "manager.sqlite3"));
            await store.InitAsync();
            return store;
        }

        public string ArmaPath(string name) => System.IO.Path.Combine(Config.Arma3Dir, name);

        public string WorkshopSource(string id, int bytes = 1)
        {
            var source = Directory.CreateDirectory(WorkshopStorage.Source(Config, id)).FullName;
            Directory.CreateDirectory(System.IO.Path.Combine(source, "addons"));
            File.WriteAllBytes(System.IO.Path.Combine(source, "addons", "mod.pbo"), new byte[bytes]);
            return source;
        }

        /// <summary>
        /// Creates a directory link. Windows without Developer Mode cannot create symbolic links, so this falls back
        /// to a junction, which .NET reports through the same LinkTarget API. Fails the test if neither works.
        /// </summary>
        public void Link(string link, string target)
        {
            try { Directory.CreateSymbolicLink(link, target); }
            catch (IOException) when (OperatingSystem.IsWindows())
            {
                using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                })!;
                process.WaitForExit();
            }
            Assert.True(WorkshopStorage.IsSymbolicLink(link), $"could not create a directory link at {link}");
        }

        /// <summary>Makes deleting <paramref name="directory"/> fail until disposed.</summary>
        public static IDisposable BlockDeletion(string directory)
        {
            var file = System.IO.Path.Combine(directory, "addons", "mod.pbo");
            if (OperatingSystem.IsWindows())
                return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            var addons = System.IO.Path.Combine(directory, "addons");
            var original = File.GetUnixFileMode(addons);
            File.SetUnixFileMode(addons, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return new Restore(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(addons, original); });
        }

        sealed class Restore(Action action) : IDisposable
        {
            public void Dispose() => action();
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) RemoveTree(Root);
        }

        // Removes links without following them, so cleanup never touches a link target outside the fixture.
        static void RemoveTree(string path)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                if (WorkshopStorage.IsSymbolicLink(entry))
                {
                    try { Directory.Delete(entry); } catch { File.Delete(entry); }
                }
                else if (Directory.Exists(entry)) RemoveTree(entry);
                else File.Delete(entry);
            }
            Directory.Delete(path);
        }
    }
}
