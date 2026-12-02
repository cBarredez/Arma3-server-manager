using Arma3Manager.Api.Application;
using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Contracts;
using Microsoft.Data.Sqlite;

namespace Arma3Manager.Api.Infrastructure.Persistence;

/// <summary>Result of an explicit mod sync against the Arma root.</summary>
public sealed record ModSyncResult(List<Mod> Mods, int Added, int Pruned, int LinksFixed, int Repaired);

/// <summary>A mod that a modlist deletion keeps because other modlists still use it.</summary>
public sealed record SharedMod(Mod Mod, List<string> UsedBy);

/// <summary>What deleting a modlist "with its mods" would remove, and what it keeps.</summary>
public sealed record ModlistRemovalPlan(string ModlistId, string ModlistName, List<Mod> Remove, List<SharedMod> KeptShared);

/// <summary>
/// The <c>mods</c> table. Every change goes through <see cref="MutateModsAsync{T}"/>: one in-process gate plus one
/// SQLite transaction that reads, changes and writes back only the rows that differ. The previous
/// "read everything, then delete-all + insert-all on another connection" pattern let a background Workshop
/// install, a page refresh and an uninstall overwrite each other (lost or resurrected mods).
/// </summary>
public sealed partial class SqliteStore
{
    readonly SemaphoreSlim modsGate = new(1, 1);

    // ── Reads (no gate needed: they only ever see committed transactions) ─────────────────────────

    public async Task<List<Mod>> GetModsAsync()
    {
        await using var connection = Open();
        return ReadMods(connection, null);
    }

    public async Task<Mod?> GetModAsync(string id) => (await GetModsAsync()).FirstOrDefault(mod => mod.Id == id);

    public async Task<List<string>> GetActiveModsAsync() => (await GetModsAsync()).Where(mod => mod.Active).Select(mod => mod.Path).ToList();

    public async Task<List<Mod>> GetActiveWorkshopModsAsync() => (await GetModsAsync())
        .Where(mod => mod.Active && !string.IsNullOrWhiteSpace(mod.WorkshopId))
        .GroupBy(mod => mod.WorkshopId, StringComparer.Ordinal)
        .Select(group => group.First())
        .ToList();

    // ── Writes ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Explicit reconciliation with disk (the Mods page "refresh"/open, and startup). Never runs on a plain read.
    /// If the Arma root itself is missing (volume not mounted) nothing is pruned.
    /// </summary>
    public Task<ModSyncResult> SyncModsAsync(AppConfig config) => MutateModsAsync(mods =>
    {
        var root = config.Arma3Dir;
        if (!Directory.Exists(root)) return (mods, new ModSyncResult(mods, 0, 0, 0, 0));

        lock (WorkshopStorage.FileSystemLock)
        {
            var linksFixed = WorkshopStorage.HealReferences(config);

            // A Workshop row whose folder moved but whose download is still there is re-pointed, not forgotten.
            var repaired = 0;
            for (var index = 0; index < mods.Count; index++)
            {
                var mod = mods[index];
                if (mod.WorkshopId is null || Directory.Exists(mod.Path) || !WorkshopStorage.IsInstalled(config, mod.WorkshopId)) continue;
                var reference = WorkshopStorage.Reference(config, mod.WorkshopId);
                mods[index] = mod with { Path = Directory.Exists(reference) ? reference : WorkshopStorage.Source(config, mod.WorkshopId) };
                repaired++;
            }

            var kept = mods.Where(mod => string.IsNullOrWhiteSpace(mod.Path) || Directory.Exists(mod.Path)).ToList();
            var pruned = mods.Count - kept.Count;

            // Restore the Workshop identity of rows the old prefix bug turned into anonymous "local" mods.
            for (var index = 0; index < kept.Count; index++)
            {
                var mod = kept[index];
                if (mod.WorkshopId is not null || string.IsNullOrWhiteSpace(mod.Path)) continue;
                var id = WorkshopStorage.WorkshopIdOf(config, mod.Path);
                if (id is null || kept.Any(other => other.WorkshopId == id)) continue;
                kept[index] = mod with { WorkshopId = id };
                repaired++;
            }

            var added = 0;
            foreach (var directory in Directory.EnumerateDirectories(root, "@*"))
            {
                var workshopId = WorkshopStorage.WorkshopIdOf(config, directory);
                var known = kept.Any(mod => SamePath(mod.Path, directory) || (workshopId is not null && mod.WorkshopId == workshopId));
                if (known) continue;
                kept.Add(new Mod(Guid.NewGuid().ToString("n"), Path.GetFileName(directory), directory, true, workshopId));
                added++;
            }

            return (kept, new ModSyncResult(kept, added, pruned, linksFixed, repaired));
        }
    });

    public Task<Mod?> SetModActiveAsync(string id, bool active) => MutateModsAsync(mods =>
    {
        var index = mods.FindIndex(item => item.Id == id);
        if (index < 0) return (mods, (Mod?)null);
        mods[index] = mods[index] with { Active = active };
        return (mods, mods[index]);
    });

    /// <summary>
    /// Inserts or replaces a mod, matching an existing row by Workshop id (when the new mod has one) or by path.
    /// Keeps the existing row id so the panel's toggles keep working after a re-install or startup update check.
    /// </summary>
    public Task UpsertModAsync(Mod mod) => MutateModsAsync(mods =>
    {
        var existing = mods.FirstOrDefault(item => SameMod(item, mod));
        mods.RemoveAll(item => SameMod(item, mod));
        mods.Add(existing is null ? mod : mod with { Id = existing.Id });
        return (mods, true);
    });

    public Task NormalizeWorkshopModPathsAsync(AppConfig config) => MutateModsAsync(mods =>
    {
        lock (WorkshopStorage.FileSystemLock)
        {
            var workshopIds = mods.Where(mod => !string.IsNullOrWhiteSpace(mod.WorkshopId)).Select(mod => mod.WorkshopId!).ToHashSet(StringComparer.Ordinal);
            var normalized = mods
                // Drops anonymous "@<id>" rows that duplicate a real Workshop row.
                .Where(mod => mod.WorkshopId is not null || !workshopIds.Contains(Path.GetFileName(mod.Path).TrimStart('@')))
                .Select(mod => mod.WorkshopId is null || !WorkshopStorage.IsInstalled(config, mod.WorkshopId)
                    ? mod
                    : mod with
                    {
                        Path = Directory.Exists(WorkshopStorage.Reference(config, mod.WorkshopId))
                            ? WorkshopStorage.Reference(config, mod.WorkshopId)
                            : WorkshopStorage.Source(config, mod.WorkshopId)
                    })
                .GroupBy(mod => mod.WorkshopId ?? $"path:{FullPathOrEmpty(mod.Path)}")
                .Select(group => group.First())
                .ToList();
            return (normalized, true);
        }
    });

    public Task<Mod?> DeleteModAsync(string id) => MutateModsAsync(mods =>
    {
        var mod = mods.FirstOrDefault(item => item.Id == id);
        if (mod is null) return (mods, (Mod?)null);
        mods.RemoveAll(item => item.Id == id);
        return (mods, mod);
    });

    /// <summary>
    /// Forgets the mods whose folder was <paramref name="target"/> or lived inside it. Deleting a single file inside a
    /// mod no longer drops the mod, and deleting "@12" no longer drops "@123456".
    /// </summary>
    public Task<int> RemoveModsForDeletedPathAsync(string target) => MutateModsAsync(mods =>
    {
        var keep = mods.Where(mod => string.IsNullOrWhiteSpace(mod.Path) || !PathGuard.IsSameOrInside(mod.Path, target)).ToList();
        return (keep, mods.Count - keep.Count);
    });

    public async Task<ModlistState> ActivateModlistAsync(string id)
    {
        var state = await GetModlistsAsync();
        var active = state.Lists.FirstOrDefault(list => list.Id == id);
        if (active is null) return state;
        await SetRawStateAsync("active-modlist", id);
        var ids = active.Mods.Select(mod => mod.WorkshopId).ToHashSet();
        await MutateModsAsync(mods => (mods.Select(mod => mod.WorkshopId is null ? mod : mod with { Active = ids.Contains(mod.WorkshopId) }), true));
        return await GetModlistsAsync();
    }

    public async Task<ModlistState> DeactivateModlistAsync(string id)
    {
        var state = await GetModlistsAsync();
        var active = state.Lists.FirstOrDefault(list => list.Id == id);
        if (active is null || state.ActiveModlistId != id) return state;
        var ids = active.Mods.Select(mod => mod.WorkshopId).ToHashSet();
        await MutateModsAsync(mods => (mods.Select(mod => mod.WorkshopId is not null && ids.Contains(mod.WorkshopId) ? mod with { Active = false } : mod), true));
        await DeleteRawStateAsync("active-modlist");
        return await GetModlistsAsync();
    }

    /// <summary>Names of the saved modlists that include <paramref name="workshopId"/>.</summary>
    public async Task<List<string>> GetModlistsUsingAsync(string? workshopId, string? exceptModlistId = null)
    {
        if (string.IsNullOrWhiteSpace(workshopId)) return [];
        return (await GetModlistsAsync()).Lists
            .Where(list => list.Id != exceptModlistId && list.Mods.Any(mod => mod.WorkshopId == workshopId))
            .Select(list => list.Name)
            .ToList();
    }

    /// <summary>
    /// Splits a modlist's installed mods into the ones only it uses (safe to delete) and the ones another modlist
    /// still needs (kept). Read-only: callers delete files first, then rows.
    /// </summary>
    public async Task<ModlistRemovalPlan?> GetModlistRemovalPlanAsync(string id)
    {
        var state = await GetModlistsAsync();
        var list = state.Lists.FirstOrDefault(item => item.Id == id);
        if (list is null) return null;
        var ids = list.Mods.Select(mod => mod.WorkshopId).Where(value => !string.IsNullOrWhiteSpace(value)).ToHashSet(StringComparer.Ordinal);
        var others = state.Lists.Where(item => item.Id != id).ToList();
        var remove = new List<Mod>();
        var kept = new List<SharedMod>();
        foreach (var mod in (await GetModsAsync()).Where(mod => mod.WorkshopId is not null && ids.Contains(mod.WorkshopId)))
        {
            var usedBy = others.Where(other => other.Mods.Any(item => item.WorkshopId == mod.WorkshopId)).Select(other => other.Name).ToList();
            if (usedBy.Count > 0) kept.Add(new(mod, usedBy));
            else remove.Add(mod);
        }
        return new(list.Id, list.Name, remove, kept);
    }

    // ── Plumbing ──────────────────────────────────────────────────────────────────────────────────

    async Task<T> MutateModsAsync<T>(Func<List<Mod>, (IEnumerable<Mod> Mods, T Result)> change)
    {
        await modsGate.WaitAsync();
        try
        {
            await using var connection = Open();
            await using var transaction = connection.BeginTransaction(deferred: false);
            var current = ReadMods(connection, transaction);
            var (next, result) = change(current.ToList());
            WriteModChanges(connection, transaction, current, next);
            await transaction.CommitAsync();
            return result;
        }
        finally
        {
            modsGate.Release();
        }
    }

    static List<Mod> ReadMods(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select id,name,path,active,workshop_id from mods order by rowid";
        using var reader = command.ExecuteReader();
        var result = new List<Mod>();
        while (reader.Read())
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3) == 1, reader.IsDBNull(4) ? null : reader.GetString(4)));
        return result;
    }

    /// <summary>Applies only the differences: deletes rows that disappeared, inserts new ones, updates changed ones.</summary>
    static void WriteModChanges(SqliteConnection connection, SqliteTransaction transaction, List<Mod> current, IEnumerable<Mod> next)
    {
        var desired = new List<Mod>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mod in next)
            if (seen.Add(mod.Id)) desired.Add(mod);

        var existing = current.ToDictionary(mod => mod.Id, StringComparer.Ordinal);

        foreach (var gone in current.Where(mod => !seen.Contains(mod.Id)))
        {
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "delete from mods where id=$id";
            delete.Parameters.AddWithValue("$id", gone.Id);
            delete.ExecuteNonQuery();
        }

        foreach (var mod in desired)
        {
            if (existing.TryGetValue(mod.Id, out var before) && before == mod) continue;
            using var upsert = connection.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText = before is null
                ? "insert into mods(id,name,path,active,workshop_id) values($id,$name,$path,$active,$wid)"
                : "update mods set name=$name, path=$path, active=$active, workshop_id=$wid where id=$id";
            upsert.Parameters.AddWithValue("$id", mod.Id);
            upsert.Parameters.AddWithValue("$name", mod.Name);
            upsert.Parameters.AddWithValue("$path", mod.Path);
            upsert.Parameters.AddWithValue("$active", mod.Active ? 1 : 0);
            upsert.Parameters.AddWithValue("$wid", (object?)mod.WorkshopId ?? DBNull.Value);
            upsert.ExecuteNonQuery();
        }
    }

    static bool SameMod(Mod existing, Mod candidate) =>
        (candidate.WorkshopId is not null && existing.WorkshopId == candidate.WorkshopId) || SamePath(existing.Path, candidate.Path);

    static bool SamePath(string a, string b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && PathGuard.PathsEqual(a, b);

    static string FullPathOrEmpty(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }
}
