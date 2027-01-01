using System.Threading.RateLimiting;
using EssentialCSharp.Web.Services;

namespace EssentialCSharp.Web.Tests;

public class OwnedChainedRateLimiterTests
{
    private static FixedWindowRateLimiter ShortWindow() => new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = 5,
        Window = TimeSpan.FromSeconds(1),
        QueueLimit = 0,
    });

    private static FixedWindowRateLimiter Limiter(int permits) => new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
    });

    [Test]
    public async Task ARequest_IsRejectedWhenAnyLimiterInTheChainIsExhausted()
    {
        using OwnedChainedRateLimiter chain = new(Limiter(5), Limiter(1));

        using RateLimitLease first = chain.AttemptAcquire();
        using RateLimitLease second = chain.AttemptAcquire();

        using (Assert.Multiple())
        {
            await Assert.That(first.IsAcquired).IsTrue();
            await Assert.That(second.IsAcquired).IsFalse();
        }
    }

    [Test]
    public async Task TheChain_StaysInUse_WhileTheLongLimiterStillCountsRecentRequests()
    {
        // A partitioned limiter drops partitions that report idle, so if the chain reported idle once the short window
        // refilled, the long window's count would be thrown away and its cap would reset.
        using OwnedChainedRateLimiter chain = new(ShortWindow(), Limiter(3));
        for (int i = 0; i < 4; i++)
        {
            using RateLimitLease lease = chain.AttemptAcquire();
        }

        await Task.Delay(TimeSpan.FromSeconds(2.5));

        await Assert.That(chain.IdleDuration).IsNull();
    }

    [Test]
    public async Task TheChain_IsIdle_OnceEveryLimiterIsIdle()
    {
        using OwnedChainedRateLimiter chain = new(ShortWindow(), ShortWindow());
        RateLimitLease lease = chain.AttemptAcquire();
        lease.Dispose();

        await Task.Delay(TimeSpan.FromSeconds(2.5));

        await Assert.That(chain.IdleDuration).IsNotNull();
    }

    [Test]
    public async Task Disposing_DisposesTheInnerLimiters()
    {
        // RateLimiter.CreateChained alone leaves them (and their timers) alive when a partition is dropped.
        FixedWindowRateLimiter perMinute = Limiter(5);
        FixedWindowRateLimiter perHour = Limiter(5);
        OwnedChainedRateLimiter chain = new(perMinute, perHour);

        chain.Dispose();

        using (Assert.Multiple())
        {
            await Assert.That(() => perMinute.AttemptAcquire()).Throws<ObjectDisposedException>();
            await Assert.That(() => perHour.AttemptAcquire()).Throws<ObjectDisposedException>();
        }
    }
}
