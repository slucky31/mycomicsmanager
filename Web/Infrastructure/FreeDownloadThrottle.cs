using System.Collections.Concurrent;

namespace Web.Infrastructure;

// When the next free download of each host may start (FreeDownload:MinInterval). Kept in memory: after a restart
// the first one may come too early, the host then shows no link and that decision fails like any other.
internal sealed class FreeDownloadThrottle(TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextStart = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan WaitBefore(string host)
    {
        var now = timeProvider.GetUtcNow();
        return _nextStart.TryGetValue(host, out var next) && next > now ? next - now : TimeSpan.Zero;
    }

    public void Hold(string host, TimeSpan interval) => _nextStart[host] = timeProvider.GetUtcNow() + interval;
}
