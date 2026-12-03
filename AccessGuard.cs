using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PhoneRemote;

/// <summary>
/// Gatekeeper for every entry point. Three jobs: verify the PIN, throttle
/// brute-force attempts, and reject requests that originate from another site.
///
/// The origin check is the important one. Browsers do not apply CORS to
/// WebSocket connections the way they do to fetch, so any page the user visits
/// can open a socket to this server and learn from onopen versus onerror
/// whether a guessed PIN was right. Without this check a four digit PIN is
/// 10,000 guesses that a script burns through in seconds, and the prize is
/// full mouse and keyboard control.
/// </summary>
internal sealed class AccessGuard(string pin)
{
    private readonly byte[] _pin = Encoding.UTF8.GetBytes(pin);
    private readonly ConcurrentDictionary<IPAddress, Attempts> _attempts = new();

    private const int MaxFailures = 5;
    private const int MaxTrackedClients = 1024;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);

    private sealed class Attempts
    {
        public int Failures;
        public DateTimeOffset WindowStart;
        public DateTimeOffset LockedUntil;
    }

    public enum Verdict
    {
        Allowed,
        BadPin,
        Throttled,
        ForeignOrigin
    }

    public Verdict Check(HttpContext context)
    {
        if (!IsOriginAllowed(context)) return Verdict.ForeignOrigin;

        var client = context.Connection.RemoteIpAddress ?? IPAddress.None;
        var now = DateTimeOffset.UtcNow;

        // Bounded on a LAN by the number of devices, but a hostile client can
        // spoof nothing here and still only occupy one entry per real address.
        if (_attempts.Count > MaxTrackedClients) PruneExpired(now);

        var record = _attempts.GetOrAdd(client, _ => new Attempts { WindowStart = now });

        lock (record)
        {
            if (record.LockedUntil > now) return Verdict.Throttled;

            // Failures older than the window should not count toward a lockout.
            if (now - record.WindowStart > FailureWindow)
            {
                record.Failures = 0;
                record.WindowStart = now;
            }

            if (PinMatches(context.Request.Query["pin"]))
            {
                record.Failures = 0;
                return Verdict.Allowed;
            }

            record.Failures++;
            if (record.Failures >= MaxFailures)
            {
                record.LockedUntil = now + LockoutDuration;
                record.Failures = 0;
                record.WindowStart = now;
            }

            return Verdict.BadPin;
        }
    }

    /// <summary>
    /// A legitimate request either carries no Origin at all, or carries the
    /// origin of this server, because this server is what served the page.
    /// </summary>
    private static bool IsOriginAllowed(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();

        // Non-browser clients send no Origin. The threat being blocked here is
        // a web page, and browsers always send one on a WebSocket handshake.
        if (string.IsNullOrEmpty(origin)) return true;

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed)) return false;

        var host = context.Request.Host;
        if (!string.Equals(parsed.Host, host.Host, StringComparison.OrdinalIgnoreCase))
            return false;

        return !host.Port.HasValue || parsed.Port == host.Port.Value;
    }

    private bool PinMatches(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;

        // Length mismatch returns false rather than throwing, so this also
        // covers a wrong-length guess.
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(candidate), _pin);
    }

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var (address, record) in _attempts)
        {
            lock (record)
            {
                var idle = now - record.WindowStart > FailureWindow;
                if (idle && record.LockedUntil <= now) _attempts.TryRemove(address, out _);
            }
        }
    }
}
