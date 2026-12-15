using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using KultVibe.Application.Identity;
using Microsoft.Extensions.Options;

namespace KultVibe.Infrastructure.Identity;

/// <summary>Bound from "Security:Lockout".</summary>
public sealed class LockoutOptions
{
    public const string SectionName = "Security:Lockout";
    public int AccountThreshold { get; set; } = 5;
    public int IpThreshold { get; set; } = 5;
    public int FirstDelaySeconds { get; set; } = 30;
    public int MaxDelayMinutes { get; set; } = 15;
    /// <summary>Failures are forgotten this long after the last one.</summary>
    public int ResetAfterMinutes { get; set; } = 15;
}

/// <summary>In-process lockout state (one API instance; keys are hashed so emails are not held in clear).</summary>
public sealed class InMemoryLoginLockout : ILoginLockout
{
    private sealed class Entry { public int Failures; public DateTime LastFailure; public DateTime LockedUntil; }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private readonly TimeProvider _time;
    private readonly LockoutOptions _options;
    private int _calls;

    public InMemoryLoginLockout(TimeProvider time, IOptions<LockoutOptions> options)
    {
        _time = time; _options = options.Value;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string AccountKey(string email) => "a:" + Hash(email);
    private static string IpKey(string ip) => "i:" + Hash(ip);

    public TimeSpan? RetryAfter(string email, string? ip)
    {
        var now = Now;
        var wait = Remaining(AccountKey(email), now);
        if (ip is not null) { var ipWait = Remaining(IpKey(ip), now); if (ipWait > wait) wait = ipWait; }
        return wait > TimeSpan.Zero ? wait : null;
    }

    public int RecordFailure(string email, string? ip)
    {
        var count = Fail(AccountKey(email), _options.AccountThreshold);
        if (ip is not null) Fail(IpKey(ip), _options.IpThreshold);
        if (Interlocked.Increment(ref _calls) % 500 == 0) Sweep();
        return count;
    }

    public void RecordSuccess(string email) => _entries.TryRemove(AccountKey(email), out _);

    private TimeSpan Remaining(string key, DateTime now)
    {
        if (!_entries.TryGetValue(key, out var e)) return TimeSpan.Zero;
        lock (e) return e.LockedUntil > now ? e.LockedUntil - now : TimeSpan.Zero;
    }

    private int Fail(string key, int threshold)
    {
        var now = Now;
        var e = _entries.GetOrAdd(key, _ => new Entry());
        lock (e)
        {
            if (now - e.LastFailure > TimeSpan.FromMinutes(_options.ResetAfterMinutes) && e.LockedUntil <= now) e.Failures = 0;
            e.Failures++;
            e.LastFailure = now;
            if (e.Failures >= threshold)
            {
                var exponent = Math.Min(e.Failures - threshold, 20);
                var delay = TimeSpan.FromSeconds(_options.FirstDelaySeconds * Math.Pow(2, exponent));
                var max = TimeSpan.FromMinutes(_options.MaxDelayMinutes);
                e.LockedUntil = now + (delay > max ? max : delay);
            }
            return e.Failures;
        }
    }

    private void Sweep()
    {
        var cutoff = Now - TimeSpan.FromMinutes(_options.ResetAfterMinutes + _options.MaxDelayMinutes);
        foreach (var (k, e) in _entries) { lock (e) { if (e.LastFailure < cutoff && e.LockedUntil < Now) _entries.TryRemove(k, out _); } }
    }
}
