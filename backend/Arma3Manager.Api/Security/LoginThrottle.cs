namespace Arma3Manager.Api.Security;

/// <summary>Limits for <see cref="LoginThrottle"/>.</summary>
public sealed record LoginThrottleOptions(
    int MaxFailuresPerClient = 5,
    int MaxFailuresPerAccount = 20,
    TimeSpan? Window = null,
    TimeSpan? Lockout = null,
    int MaxTrackedClients = 10_000)
{
    public TimeSpan WindowLength => Window ?? TimeSpan.FromMinutes(15);
    public TimeSpan LockoutLength => Lockout ?? TimeSpan.FromMinutes(15);
}

/// <summary>
/// Brute-force protection for the panel password. Two independent limits:
/// <list type="bullet">
/// <item>per client address: 5 failures in 15 minutes block that address for 15 minutes;</item>
/// <item>per panel account: 20 failures in 15 minutes (from any address) block the account for 15 minutes, which
/// stops an attacker who rotates addresses.</item>
/// </list>
/// While blocked the password is not even checked, so guessing during a lockout is impossible and costs no CPU.
/// Only attempts that name the real panel account count toward the account limit, which keeps memory bounded
/// (attacker-chosen usernames never become keys). State is in memory: restarting the panel resets it.
/// </summary>
public sealed class LoginThrottle(LoginThrottleOptions? options = null, Func<DateTimeOffset>? clock = null)
{
    sealed class Counter
    {
        public readonly Queue<DateTimeOffset> Failures = new();
        public DateTimeOffset LockedUntil;
    }

    readonly LoginThrottleOptions limits = options ?? new();
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    readonly Dictionary<string, Counter> clients = new(StringComparer.Ordinal);
    readonly Counter account = new();
    readonly object gate = new();

    /// <summary>How long this attempt must wait, or null when it may proceed.</summary>
    public TimeSpan? RetryAfter(string client, bool namesPanelAccount)
    {
        lock (gate)
        {
            var current = now();
            var wait = TimeSpan.Zero;
            if (clients.TryGetValue(client, out var counter) && counter.LockedUntil > current) wait = counter.LockedUntil - current;
            if (namesPanelAccount && account.LockedUntil > current && account.LockedUntil - current > wait) wait = account.LockedUntil - current;
            return wait > TimeSpan.Zero ? wait : null;
        }
    }

    /// <summary>Counts a failed attempt. Returns true when this failure started a lockout.</summary>
    public bool RecordFailure(string client, bool namesPanelAccount)
    {
        lock (gate)
        {
            var current = now();
            if (!clients.TryGetValue(client, out var counter))
            {
                if (clients.Count >= limits.MaxTrackedClients) Prune(current);
                clients[client] = counter = new Counter();
            }
            var locked = Count(counter, limits.MaxFailuresPerClient, current);
            if (namesPanelAccount) locked |= Count(account, limits.MaxFailuresPerAccount, current);
            return locked;
        }
    }

    /// <summary>A correct password clears that address's failures (not the account's, which another address may be attacking).</summary>
    public void RecordSuccess(string client)
    {
        lock (gate) clients.Remove(client);
    }

    bool Count(Counter counter, int max, DateTimeOffset current)
    {
        while (counter.Failures.Count > 0 && current - counter.Failures.Peek() > limits.WindowLength) counter.Failures.Dequeue();
        counter.Failures.Enqueue(current);
        if (counter.Failures.Count < max) return false;
        counter.Failures.Clear();
        counter.LockedUntil = current + limits.LockoutLength;
        return true;
    }

    void Prune(DateTimeOffset current)
    {
        foreach (var key in clients.Where(pair => pair.Value.LockedUntil <= current
                     && (pair.Value.Failures.Count == 0 || current - pair.Value.Failures.Last() > limits.WindowLength))
                     .Select(pair => pair.Key).ToList())
            clients.Remove(key);
        // Still full (a flood of distinct addresses): drop the oldest unlocked entries rather than grow without bound.
        if (clients.Count < limits.MaxTrackedClients) return;
        foreach (var key in clients.Where(pair => pair.Value.LockedUntil <= current)
                     .OrderBy(pair => pair.Value.Failures.Count == 0 ? DateTimeOffset.MinValue : pair.Value.Failures.Last())
                     .Take(clients.Count - limits.MaxTrackedClients + 1).Select(pair => pair.Key).ToList())
            clients.Remove(key);
    }
}
