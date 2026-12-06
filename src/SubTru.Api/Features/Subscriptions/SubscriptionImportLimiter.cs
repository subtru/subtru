using System.Threading.RateLimiting;

namespace SubTru.Api.Features.Subscriptions;

public sealed class SubscriptionImportLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> _concurrencyLimiter;
    private readonly PartitionedRateLimiter<Guid> _frequencyLimiter;
    private readonly PartitionedRateLimiter<Guid> _limiter;

    public SubscriptionImportLimiter()
    {
        _concurrencyLimiter = PartitionedRateLimiter.Create<Guid, Guid>(projectId =>
            RateLimitPartition.GetConcurrencyLimiter(projectId, _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 1,
                QueueLimit = 0
            }));

        _frequencyLimiter = PartitionedRateLimiter.Create<Guid, Guid>(projectId =>
            RateLimitPartition.GetFixedWindowLimiter(projectId, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 1,
                Window = TimeSpan.FromSeconds(5),
                QueueLimit = 0
            }));

        _limiter = PartitionedRateLimiter.CreateChained(_concurrencyLimiter, _frequencyLimiter);
    }

    public RateLimitLease AttemptAcquire(Guid projectId)
        => _limiter.AttemptAcquire(projectId);

    public void Dispose()
    {
        _limiter.Dispose();
        _frequencyLimiter.Dispose();
        _concurrencyLimiter.Dispose();
    }
}
