using System.Text.RegularExpressions;
using Arma3Manager.Api.Configuration;

namespace Arma3Manager.Api.Application;

public sealed record WorkshopStorageStatus(int DuplicateCopies);
public sealed record WorkshopStorageRepairResult(int Converted, long ReclaimedBytes);

/// <summary>
/// Workshop layout: the real download lives in <c>steamapps/workshop/content/107410/&lt;id&gt;</c> (the "source") and
/// the server loads it through an <c>@&lt;id&gt;</c> directory link in the Arma 3 root (the "reference").
/// Every mutation of that layout goes through here so link handling is consistent.
/// </summary>
public static class WorkshopStorage
{
    /// <summary>
    /// Serializes filesystem mutations of the Workshop layout (link swaps, removals) and the mod-table sync checks.
    /// Without it a reader can observe the instant between deleting "@id" and moving its replacement link into
    /// place, conclude the mod is gone, and drop its database row.
    /// </summary>
    public static readonly object FileSystemLock = new();

    static readonly Regex WorkshopId = new(@"^\d{1,20}$", RegexOptions.Compiled);

    public static bool IsValidId(string? workshopId) => workshopId is not null && WorkshopId.IsMatch(workshopId);

    public static string ContentRoot(AppConfig config) =>
        Path.Combine(config.Arma3Dir, "steamapps", "workshop", "content", "107410");

    public static string Source(AppConfig config, string workshopId) =>
        Path.Combine(ContentRoot(config), workshopId);

    public static string Reference(AppConfig config, string workshopId) =>
        Path.Combine(config.Arma3Dir, $"@{workshopId}");

    public static bool IsInstalled(AppConfig config, string workshopId) =>
        Directory.Exists(Source(config, workshopId));

    /// <summary>True for a directory link whether or not its target still exists.</summary>
    public static bool IsSymbolicLink(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget is not null; }
        catch { return false; }
    }

    /// <summary>
    /// A link whose target is gone. On Linux <see cref="Directory.Exists(string)"/> reports false for it, so code that
    /// only asks "does the directory exist?" can neither see it nor remove it. (On Windows it reports true for a broken
    /// junction instead, which is why the resolved target is checked here rather than the link.)
    /// </summary>
    public static bool IsDanglingLink(string path)
    {
        if (!IsSymbolicLink(path)) return false;
        var target = LinkTargetFullPath(path);
        return target is null || !Directory.Exists(target);
    }

    /// <summary>True when something (a directory or a link, even a broken one) occupies the path.</summary>
    public static bool EntryExists(string path) => Directory.Exists(path) || IsSymbolicLink(path);

    static string? LinkTargetFullPath(string link)
    {
        try
        {
            var target = new DirectoryInfo(link).LinkTarget;
            if (target is null) return null;
            var full = Path.IsPathRooted(target)
                ? target
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(link)) ?? "", target);
            return Path.GetFullPath(full);
        }
        catch { return null; }
    }

    static bool LinkPointsTo(string link, string expectedTarget)
    {
        var actual = LinkTargetFullPath(link);
        return actual is not null && PathGuard.PathsEqual(actual, expectedTarget);
    }

    /// <summary>
    /// The Workshop id behind <paramref name="path"/>, when it is (or links to) a folder directly inside the Workshop
    /// content root. Lets a mod found by scanning keep its identity instead of becoming an anonymous "local" mod.
    /// </summary>
    public static string? WorkshopIdOf(AppConfig config, string path)
    {
        string? candidate;
        try { candidate = IsSymbolicLink(path) ? LinkTargetFullPath(path) : Path.GetFullPath(path); }
        catch { return null; }
        if (candidate is null) return null;
        candidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(candidate);
        if (parent is null || !PathGuard.PathsEqual(parent, ContentRoot(config))) return null;
        var name = Path.GetFileName(candidate);
        return IsValidId(name) ? name : null;
    }

    public static string EnsureReference(AppConfig config, string workshopId)
    {
        var source = Source(config, workshopId);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Workshop mod {workshopId} is not installed");
        var target = Reference(config, workshopId);

        lock (FileSystemLock)
        {
            if (IsSymbolicLink(target))
            {
                if (Directory.Exists(target) && LinkPointsTo(target, source)) return target;
                // Stale or dangling link: Directory.Exists could not see it before, so creating a new link failed
                // silently and the mod ended up pointing at the raw Workshop folder. Replace it.
                try { DeleteLink(target); }
                catch { return source; }
            }
            else if (Directory.Exists(target))
            {
                // A real folder is a duplicate copy; RepairDuplicates converts it. Never overwrite it from here.
                return source;
            }

            try
            {
                Directory.CreateSymbolicLink(target, source);
                return target;
            }
            catch
            {
                // Arma accepts a relative Workshop path. Never duplicate a full mod just because links are unavailable.
                return source;
            }
        }
    }

    public static WorkshopStorageStatus Status(AppConfig config)
    {
        var root = ContentRoot(config);
        if (!Directory.Exists(root)) return new(0);
        var duplicates = Directory.EnumerateDirectories(root)
            .Select(Path.GetFileName)
            .Where(id => IsValidId(id))
            .Count(id => Directory.Exists(Reference(config, id!)) && !IsSymbolicLink(Reference(config, id!)));
        return new(duplicates);
    }

    public static WorkshopStorageRepairResult RepairDuplicates(AppConfig config)
    {
        var root = ContentRoot(config);
        if (!Directory.Exists(root)) return new(0, 0);
        var converted = 0;
        long reclaimed = 0;

        lock (FileSystemLock)
        {
            foreach (var source in Directory.EnumerateDirectories(root))
            {
                var id = Path.GetFileName(source);
                if (!IsValidId(id)) continue;
                var target = Reference(config, id);
                if (!Directory.Exists(target) || IsSymbolicLink(target)) continue;
                var temporary = target + $".a3mgr-link-{Guid.NewGuid():N}";

                try
                {
                    Directory.CreateSymbolicLink(temporary, source);
                    var bytes = Size(target);
                    Directory.Delete(target, true);
                    Directory.Move(temporary, target);
                    reclaimed += bytes;
                    converted++;
                }
                catch
                {
                    if (IsSymbolicLink(temporary)) { try { DeleteLink(temporary); } catch { /* best effort */ } }
                }
            }
        }

        return new(converted, reclaimed);
    }

    /// <summary>
    /// Removes the download first and the "@id" link last. If the download cannot be fully deleted, the link (and
    /// the mod's row) stay, so the mod remains visible and the removal can simply be retried; the pre-start update
    /// check can also repair it. Removing the link first would make the next sync forget a half-deleted mod and
    /// leave its files behind invisibly. Returns what could NOT be removed (empty = fully removed); already-missing
    /// pieces are fine, so retrying is safe. A dangling link is removed too.
    /// </summary>
    public static IReadOnlyList<string> Delete(AppConfig config, string workshopId)
    {
        var errors = new List<string>();
        if (!IsValidId(workshopId))
        {
            errors.Add($"invalid Workshop id '{workshopId}'");
            return errors;
        }

        lock (FileSystemLock)
        {
            RemoveEntry(Source(config, workshopId), errors);
            if (errors.Count > 0) return errors;
            RemoveEntry(Reference(config, workshopId), errors);
        }
        return errors;
    }

    /// <summary>
    /// Removes a mod folder that is not a Workshop item. A link is removed as a link, never followed.
    /// </summary>
    public static IReadOnlyList<string> DeleteLocal(string path)
    {
        var errors = new List<string>();
        lock (FileSystemLock) RemoveEntry(path, errors);
        return errors;
    }

    /// <summary>
    /// Fixes broken "@..." links in the Arma root: re-points "@id" at its Workshop download when that still exists,
    /// otherwise removes the dead link. Returns how many links were fixed or removed.
    /// </summary>
    public static int HealReferences(AppConfig config)
    {
        if (!Directory.Exists(config.Arma3Dir)) return 0;
        var healed = 0;
        lock (FileSystemLock)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(config.Arma3Dir, "@*").ToList())
            {
                if (!IsDanglingLink(entry)) continue;
                var id = Path.GetFileName(entry)[1..];
                try
                {
                    if (IsValidId(id) && IsInstalled(config, id)) EnsureReference(config, id);
                    else DeleteLink(entry);
                    if (!IsDanglingLink(entry)) healed++;
                }
                catch { /* left for the next sync */ }
            }
        }
        return healed;
    }

    static void RemoveEntry(string path, List<string> errors)
    {
        try
        {
            if (IsSymbolicLink(path)) DeleteLink(path);
            else if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception exception)
        {
            errors.Add($"{Path.GetFileName(path)}: {exception.Message}");
        }
    }

    static void DeleteLink(string path)
    {
        try
        {
            Directory.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Unlink semantics: removes the link itself on Unix even when it points at a directory that is gone.
            File.Delete(path);
        }
        if (IsSymbolicLink(path)) throw new IOException($"Could not remove link {path}");
    }

    /// <summary>Total bytes of the regular files below <paramref name="path"/>, without following directory links.</summary>
    public static long Size(string path)
    {
        if (IsSymbolicLink(path) || !Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path)) total += new FileInfo(file).Length;
            foreach (var directory in Directory.EnumerateDirectories(path))
                if (!IsSymbolicLink(directory)) total += Size(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* partial size is fine for a preview */ }
        return total;
    }

    public static long SizeOf(AppConfig config, string workshopId) =>
        IsValidId(workshopId) ? Size(Source(config, workshopId)) : 0;
}
