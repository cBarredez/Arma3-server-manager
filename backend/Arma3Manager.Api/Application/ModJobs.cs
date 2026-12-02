using Arma3Manager.Api.Contracts;

namespace Arma3Manager.Api.Application;

/// <summary>
/// What the panel shows for one Workshop download. States: queued, downloading, retrying, done, failed.
/// </summary>
public sealed record ModJob(
    string WorkshopId,
    string Name,
    string State,
    string Source,
    int Attempt,
    int MaxAttempts,
    string? Message,
    DateTimeOffset QueuedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

public sealed record ModJobSnapshot(IReadOnlyList<ModJob> Jobs, bool Active);

/// <summary>What a download flow reports progress through.</summary>
public interface IModJobTracker
{
    void MarkDownloading(IEnumerable<string> workshopIds);
    void MarkRetrying(string workshopId, int attempt, int maxAttempts, string? reason);
    void MarkDownloadingAgain(string workshopId);
    void MarkDone(IEnumerable<string> workshopIds);
    void MarkFailed(string workshopId, string message);
    void FailActive(IEnumerable<string> workshopIds, string message);
}

/// <summary>
/// Forwards progress only for the ids this flow registered. Keeps the pre-start update check from overwriting
/// the state of a download the admin queued separately for the same mod.
/// </summary>
public sealed class ScopedModJobTracker(IModJobTracker inner, IEnumerable<string> workshopIds) : IModJobTracker
{
    readonly HashSet<string> owned = new(workshopIds, StringComparer.Ordinal);
    IEnumerable<string> Owned(IEnumerable<string> ids) => ids.Where(owned.Contains);
    public void MarkDownloading(IEnumerable<string> workshopIds) => inner.MarkDownloading(Owned(workshopIds));
    public void MarkRetrying(string workshopId, int attempt, int maxAttempts, string? reason) { if (owned.Contains(workshopId)) inner.MarkRetrying(workshopId, attempt, maxAttempts, reason); }
    public void MarkDownloadingAgain(string workshopId) { if (owned.Contains(workshopId)) inner.MarkDownloadingAgain(workshopId); }
    public void MarkDone(IEnumerable<string> workshopIds) => inner.MarkDone(Owned(workshopIds));
    public void MarkFailed(string workshopId, string message) { if (owned.Contains(workshopId)) inner.MarkFailed(workshopId, message); }
    public void FailActive(IEnumerable<string> workshopIds, string message) => inner.FailActive(Owned(workshopIds), message);
}

/// <summary>
/// In-memory registry of Workshop downloads so the panel can show progress and failures instead of a toast that
/// says "N queued" and then nothing. One entry per Workshop id: asking again for an id that is still queued or
/// downloading is a no-op, which also protects against double clicks.
/// </summary>
public sealed class ModJobRegistry : IModJobTracker
{
    public const int MaxEntries = 200;

    readonly object gate = new();
    readonly Dictionary<string, ModJob> jobs = new(StringComparer.Ordinal);
    readonly Func<DateTimeOffset> clock;

    public ModJobRegistry() : this(() => DateTimeOffset.UtcNow) { }
    public ModJobRegistry(Func<DateTimeOffset> clock) => this.clock = clock;

    static bool IsActive(ModJob job) => job.State is "queued" or "downloading" or "retrying";

    /// <summary>Registers the mods that are not already queued/downloading and returns only those.</summary>
    public List<PresetMod> TryQueue(IEnumerable<PresetMod> mods, string source)
    {
        var accepted = new List<PresetMod>();
        lock (gate)
        {
            foreach (var mod in mods)
            {
                if (string.IsNullOrWhiteSpace(mod.WorkshopId)) continue;
                if (jobs.TryGetValue(mod.WorkshopId, out var existing) && IsActive(existing)) continue;
                var name = string.IsNullOrWhiteSpace(mod.Name) ? $"@{mod.WorkshopId}" : mod.Name;
                jobs[mod.WorkshopId] = new ModJob(mod.WorkshopId, name, "queued", source, 0, 0, null, clock(), null, null);
                accepted.Add(mod);
            }
            Trim();
        }
        return accepted;
    }

    public void MarkDownloading(IEnumerable<string> workshopIds) => Update(workshopIds, job => job with
    {
        State = "downloading",
        Attempt = Math.Max(job.Attempt, 1),
        StartedAt = job.StartedAt ?? clock(),
        Message = null,
    });

    /// <summary>Attempt 1 is the initial download; retries are 2..maxAttempts.</summary>
    public void MarkRetrying(string workshopId, int attempt, int maxAttempts, string? reason) => Update([workshopId], job => job with
    {
        State = "retrying",
        Attempt = attempt,
        MaxAttempts = maxAttempts,
        Message = reason is null ? $"Retrying ({attempt}/{maxAttempts})" : $"{reason} - retrying ({attempt}/{maxAttempts})",
    });

    public void MarkDownloadingAgain(string workshopId) => Update([workshopId], job => job with { State = "downloading", Message = null });

    public void MarkDone(IEnumerable<string> workshopIds) => Update(workshopIds, job => job with
    {
        State = "done",
        Message = null,
        FinishedAt = clock(),
    });

    public void MarkFailed(string workshopId, string message) => Update([workshopId], job => job with
    {
        State = "failed",
        Message = message,
        FinishedAt = clock(),
    });

    /// <summary>Fails everything still in flight; used when the background task itself crashed.</summary>
    public void FailActive(IEnumerable<string> workshopIds, string message)
    {
        lock (gate)
        {
            foreach (var id in workshopIds)
                if (jobs.TryGetValue(id, out var job) && IsActive(job))
                    jobs[id] = job with { State = "failed", Message = message, FinishedAt = clock() };
        }
    }

    /// <summary>A tracker that only reports on <paramref name="workshopIds"/>.</summary>
    public IModJobTracker Scoped(IEnumerable<string> workshopIds) => new ScopedModJobTracker(this, workshopIds);

    public ModJobSnapshot Snapshot()
    {
        lock (gate)
        {
            var list = jobs.Values.OrderByDescending(job => IsActive(job)).ThenByDescending(job => job.FinishedAt ?? job.QueuedAt).ToList();
            return new(list, list.Any(IsActive));
        }
    }

    public bool IsBusy(string workshopId)
    {
        lock (gate) return jobs.TryGetValue(workshopId, out var job) && IsActive(job);
    }

    public bool HasActive()
    {
        lock (gate) return jobs.Values.Any(IsActive);
    }

    /// <summary>Forgets finished (done/failed) entries and returns how many were removed.</summary>
    public int ClearFinished()
    {
        lock (gate)
        {
            var finished = jobs.Where(pair => !IsActive(pair.Value)).Select(pair => pair.Key).ToList();
            foreach (var id in finished) jobs.Remove(id);
            return finished.Count;
        }
    }

    void Update(IEnumerable<string> workshopIds, Func<ModJob, ModJob> change)
    {
        lock (gate)
        {
            foreach (var id in workshopIds)
                if (jobs.TryGetValue(id, out var job)) jobs[id] = change(job);
        }
    }

    void Trim()
    {
        if (jobs.Count <= MaxEntries) return;
        foreach (var stale in jobs.Values.Where(job => !IsActive(job)).OrderBy(job => job.FinishedAt ?? job.QueuedAt).Take(jobs.Count - MaxEntries).ToList())
            jobs.Remove(stale.WorkshopId);
    }
}
