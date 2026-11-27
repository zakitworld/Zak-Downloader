using System.Diagnostics;

namespace DownloadManager.Core;

internal sealed class TokenBucket
{
    private readonly object gate = new();
    private long rate;
    private double tokens;
    private long last = Stopwatch.GetTimestamp();

    public long Rate
    {
        get => Interlocked.Read(ref rate);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            lock (gate)
            {
                Interlocked.Exchange(ref rate, value);
                tokens = 0;
                last = Stopwatch.GetTimestamp();
            }
        }
    }

    public async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        while (bytes > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TimeSpan delay;
            lock (gate)
            {
                if (rate == 0)
                    return;
                var now = Stopwatch.GetTimestamp();
                var capacity = Math.Max(1d, rate / 4d);
                tokens = Math.Min(capacity, tokens + Stopwatch.GetElapsedTime(last, now).TotalSeconds * rate);
                last = now;
                var available = (int)Math.Min(bytes, tokens);
                tokens -= available;
                bytes -= available;
                if (bytes == 0)
                    return;
                delay = TimeSpan.FromSeconds(Math.Clamp(Math.Min(bytes, capacity) / rate, 0.001, 0.25));
            }
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }
}

