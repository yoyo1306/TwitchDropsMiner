namespace TwitchDropsMiner.Core.Services;

/// <summary>
/// Matches DevilXD/TwitchDropsMiner RateLimiter(capacity=5, window=1s) to respect Twitch GQL limits.
/// </summary>
public sealed class RateLimiter : IDisposable
{
    private readonly int _capacity;
    private readonly TimeSpan _window;
    private readonly SemaphoreSlim _concurrency;
    private readonly Queue<DateTimeOffset> _timestamps = new();
    private readonly object _lock = new();

    public RateLimiter(int capacity, TimeSpan window)
    {
        _capacity = capacity;
        _window = window;
        _concurrency = new SemaphoreSlim(capacity, capacity);
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        await _concurrency.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (true)
            {
                TimeSpan delay = TimeSpan.Zero;
                lock (_lock)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    while (_timestamps.Count > 0 && now - _timestamps.Peek() >= _window)
                    {
                        _timestamps.Dequeue();
                    }

                    if (_timestamps.Count < _capacity)
                    {
                        _timestamps.Enqueue(now);
                        break;
                    }

                    delay = _window - (now - _timestamps.Peek()) + TimeSpan.FromMilliseconds(15);
                }

                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            _concurrency.Release();
            throw;
        }

        return new Releaser(_concurrency);
    }

    public void Dispose() => _concurrency.Dispose();

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}

public sealed class ExponentialBackoff
{
    private readonly double _base;
    private readonly double _variance;
    private readonly double _maximum;

    public int Steps { get; private set; }

    public ExponentialBackoff(double @base = 2.0, double variance = 0.1, double maximum = 300.0)
    {
        _base = @base;
        _variance = variance;
        _maximum = maximum;
    }

    public double NextSeconds()
    {
        double factor = (1.0 - _variance) + (Random.Shared.NextDouble() * 2.0 * _variance);
        double value = Math.Pow(_base, Steps) * factor;
        if (value > _maximum)
        {
            return _maximum;
        }
        Steps++;
        return value;
    }

    public void Reset() => Steps = 0;
}
