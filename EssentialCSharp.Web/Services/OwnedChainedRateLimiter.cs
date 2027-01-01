using System.Threading.RateLimiting;

namespace EssentialCSharp.Web.Services;

/// <summary>
/// <see cref="RateLimiter.CreateChained"/> over limiters that this instance owns: a lease must be granted by every
/// limiter in order, the chain is idle only when every limiter is idle, and disposing it disposes them too.
/// </summary>
/// <remarks>
/// Two things <see cref="RateLimiter.CreateChained"/> alone gets wrong for a partition of a partitioned limiter, which
/// is disposed once it reports itself idle for a few seconds:
/// <list type="bullet">
/// <item>It reports idle as soon as <em>any</em> inner limiter is idle. With a per-minute limit chained to a per-hour
/// cap, the partition was thrown away a minute after the last request, hourly count and all, so the next request got a
/// fresh hourly budget.</item>
/// <item>It leaves its inner limiters (each with its own replenishment timer) to the caller, so they leaked with
/// every dropped partition.</item>
/// </list>
/// </remarks>
internal sealed class OwnedChainedRateLimiter : RateLimiter
{
    private readonly RateLimiter[] _Limiters;
    private readonly RateLimiter _Chain;

    public OwnedChainedRateLimiter(params RateLimiter[] limiters)
    {
        _Limiters = limiters;
        _Chain = CreateChained(limiters);
    }

    /// <summary>
    /// <see langword="null"/> (in use) while any limiter is in use, for example while the hourly limit still counts
    /// recent requests; otherwise how long the most recently used limiter has been idle.
    /// </summary>
    public override TimeSpan? IdleDuration
    {
        get
        {
            TimeSpan? idle = null;
            foreach (RateLimiter limiter in _Limiters)
            {
                if (limiter.IdleDuration is not { } limiterIdle)
                {
                    return null;
                }
                idle = idle is null || limiterIdle < idle ? limiterIdle : idle;
            }
            return idle;
        }
    }

    public override RateLimiterStatistics? GetStatistics() => _Chain.GetStatistics();

    protected override RateLimitLease AttemptAcquireCore(int permitCount) => _Chain.AttemptAcquire(permitCount);

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken) =>
        _Chain.AcquireAsync(permitCount, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _Chain.Dispose();
            foreach (RateLimiter limiter in _Limiters)
            {
                limiter.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _Chain.DisposeAsync();
        foreach (RateLimiter limiter in _Limiters)
        {
            await limiter.DisposeAsync();
        }
        await base.DisposeAsyncCore();
    }
}
