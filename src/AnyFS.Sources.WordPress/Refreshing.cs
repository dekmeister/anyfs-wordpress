namespace AnyFS.Sources.WordPress;

/// <summary>
/// Something read from the site and used for a while: the first caller waits for it to be read; once it is older than
/// <c>every</c>, the next caller starts it being read again and is answered from the old one meanwhile, as is everyone until
/// the new one is in. One read at a time, whoever asks. A read that fails leaves the old one in place, tried again after half a
/// minute; with no old one, it fails its callers and the next caller tries again. A read is the source's, not a caller's: a
/// caller who gives up leaves it running for the others.
/// </summary>
internal sealed class Refreshing<T>(Func<CancellationToken, Task<T>> read, TimeSpan every, CancellationToken stopping, Action<Exception>? failed = null, Action? succeeded = null, TimeProvider? time = null)
    where T : class
{
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private T? _value;
    private DateTimeOffset _due;
    private Task<T>? _reading;

    /// <summary>What was last read, or null before the first read is in.</summary>
    public T? Current
    {
        get
        {
            lock (_gate)
            {
                return _value;
            }
        }
    }

    public Task<T> GetAsync(CancellationToken ct)
    {
        Task<T> reading;
        lock (_gate)
        {
            if (_reading is null && (_value is null || _time.GetUtcNow() >= _due))
            {
                _reading = ReadAsync();
            }

            if (_value is not null)
            {
                return Task.FromResult(_value);
            }

            reading = _reading!;
        }

        return reading.WaitAsync(ct);
    }

    private async Task<T> ReadAsync()
    {
        // out of the lock before anything is asked
        await Task.Yield();
        try
        {
            var value = await read(stopping).ConfigureAwait(false);
            lock (_gate)
            {
                _value = value;
                _due = _time.GetUtcNow() + every;
                _reading = null;
            }

            succeeded?.Invoke();
            return value;
        }
        catch (Exception ex)
        {
            bool held;
            lock (_gate)
            {
                _reading = null;
                held = _value is not null;
                if (held)
                {
                    _due = _time.GetUtcNow() + (every < RetryAfter ? every : RetryAfter);
                }
            }

            if (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
            {
                failed?.Invoke(ex);
            }

            if (held)
            {
                // nobody waits on a read made behind an answer already given: what it failed with is said above, not thrown
                return Current!;
            }

            throw;
        }
    }
}
