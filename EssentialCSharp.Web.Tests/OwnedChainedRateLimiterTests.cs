using System.Threading.RateLimiting;
using EssentialCSharp.Web.Services;

namespace EssentialCSharp.Web.Tests;

public class OwnedChainedRateLimiterTests
{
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
