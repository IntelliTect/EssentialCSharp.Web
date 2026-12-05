using System.Threading.RateLimiting;

namespace EssentialCSharp.Web.Services;

/// <summary>
/// <see cref="RateLimiter.CreateChained"/> over limiters that this instance owns: a lease must be granted by every
/// limiter in order, and disposing this limiter disposes them too.
/// </summary>
/// <remarks>
/// <see cref="RateLimiter.CreateChained"/> leaves its inner limiters to the caller. In a partitioned limiter the
/// partition's limiter is disposed when the partition goes idle, so without this the inner limiters (each with its
/// own replenishment timer) would leak for every user or IP that ever made a request.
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

    public override TimeSpan? IdleDuration => _Chain.IdleDuration;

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
