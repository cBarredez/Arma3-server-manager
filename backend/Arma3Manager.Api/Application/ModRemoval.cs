using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Contracts;
using Arma3Manager.Api.Infrastructure.Persistence;

namespace Arma3Manager.Api.Application;

/// <summary>Outcome of removing one mod. <see cref="Removed"/> is false when any file could not be deleted.</summary>
public sealed record ModRemovalOutcome(Mod Mod, bool Removed, long FreedBytes, IReadOnlyList<string> Errors);

/// <summary>What removing a mod would do; shown to the user before confirming.</summary>
public sealed record ModRemovalPreview(string Id, string Name, string? WorkshopId, long Bytes, List<string> UsedByModlists);

/// <summary>
/// Uninstalls mods in a safe order: files first, database row last. If any file cannot be deleted the row stays,
/// so the mod remains visible and the user can retry (the operation is idempotent). The old order removed the row
/// first, which hid half-deleted mods from the panel while they kept using disk.
/// </summary>
public static class ModRemoval
{
    /// <summary>
    /// The Workshop id behind a mod row: its own, or the one its folder links to (rows created by the old
    /// path-prefix bug lost their id but still point at the Workshop download).
    /// </summary>
    public static string? ResolveWorkshopId(AppConfig config, Mod mod) =>
        mod.WorkshopId ?? (string.IsNullOrWhiteSpace(mod.Path) ? null : WorkshopStorage.WorkshopIdOf(config, mod.Path));

    public static async Task<ModRemovalPreview> PreviewAsync(AppConfig config, SqliteStore store, Mod mod)
    {
        var workshopId = ResolveWorkshopId(config, mod);
        var bytes = workshopId is not null
            ? WorkshopStorage.SizeOf(config, workshopId)
            : string.IsNullOrWhiteSpace(mod.Path) ? 0 : WorkshopStorage.Size(mod.Path);
        return new(mod.Id, mod.Name, workshopId, bytes, await store.GetModlistsUsingAsync(workshopId));
    }

    public static async Task<ModRemovalOutcome> RemoveAsync(AppConfig config, SqliteStore store, Mod mod)
    {
        var workshopId = ResolveWorkshopId(config, mod);
        long bytes = 0;
        IReadOnlyList<string> errors;
        var touched = new List<string>();

        if (workshopId is not null)
        {
            bytes = WorkshopStorage.SizeOf(config, workshopId);
            errors = WorkshopStorage.Delete(config, workshopId);
            touched.Add(WorkshopStorage.Reference(config, workshopId));
            touched.Add(WorkshopStorage.Source(config, workshopId));
            // An anonymous duplicate row may point somewhere else (e.g. a renamed link); remove that entry too.
            if (errors.Count == 0 && !string.IsNullOrWhiteSpace(mod.Path) && !touched.Any(path => PathGuard.PathsEqual(path, mod.Path)) && IsInsideServerRoot(config, mod.Path))
            {
                errors = WorkshopStorage.DeleteLocal(mod.Path);
                touched.Add(mod.Path);
            }
        }
        else if (string.IsNullOrWhiteSpace(mod.Path))
        {
            errors = [];
        }
        else if (!IsInsideServerRoot(config, mod.Path))
        {
            errors = [$"{mod.Name}: its folder is outside the server folder, so it was not deleted"];
        }
        else
        {
            bytes = WorkshopStorage.Size(mod.Path);
            errors = WorkshopStorage.DeleteLocal(mod.Path);
            touched.Add(mod.Path);
        }

        // Keep the File Manager index honest even after a partial failure.
        foreach (var path in touched.Where(path => IsInsideServerRoot(config, path)))
            await store.RemoveFileIndexForDeletedPathAsync(PathGuard.Relative(config.Arma3Dir, path));

        if (errors.Count > 0) return new(mod, false, 0, errors);

        // Files are gone: now forget the row, plus any duplicate rows pointing at the same folders.
        foreach (var path in touched) await store.RemoveModsForDeletedPathAsync(path);
        await store.DeleteModAsync(mod.Id);
        return new(mod, true, bytes, []);
    }

    static bool IsInsideServerRoot(AppConfig config, string path) =>
        PathGuard.IsSameOrInside(path, config.Arma3Dir) && !PathGuard.PathsEqual(path, config.Arma3Dir);
}
