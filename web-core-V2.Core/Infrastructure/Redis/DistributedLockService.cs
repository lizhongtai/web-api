using System.Collections.Concurrent;

namespace web_core_V2.Core.Infrastructure.Redis;

public interface IDistributedLockHandle : IAsyncDisposable
{
    bool Acquired { get; }
}

public interface IDistributedLockService
{
    /// <summary>获取短事务锁（锁只保护短事务，不能包住第三方调用）</summary>
    Task<IDistributedLockHandle> LockAsync(string key, TimeSpan expiry, CancellationToken cancellationToken = default);
}

public sealed class RedisDistributedLockService(IRedisService redis) : IDistributedLockService
{
    private readonly TimeSpan _defaultWait = TimeSpan.FromSeconds(5);

    public async Task<IDistributedLockHandle> LockAsync(
        string key,
        TimeSpan expiry,
        CancellationToken cancellationToken = default)
    {
        var lockKey = $"lock:{key}";
        var token = Guid.NewGuid().ToString("N");

        if (await redis.SetNotExistsAsync(lockKey, token, expiry))
        {
            return new LockHandle(redis, lockKey, token, true);
        }

        var deadline = DateTime.UtcNow.Add(_defaultWait);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await redis.SetNotExistsAsync(lockKey, token, expiry))
            {
                return new LockHandle(redis, lockKey, token, true);
            }

            await Task.Delay(50, cancellationToken);
        }

        return new LockHandle(redis, lockKey, token, false);
    }

    private sealed class LockHandle(IRedisService redis, string key, string token, bool acquired)
        : IDistributedLockHandle
    {
        public bool Acquired { get; } = acquired;

        public async ValueTask DisposeAsync()
        {
            if (Acquired)
            {
                await redis.ReleaseAsync(key, token);
            }
        }
    }
}

/// <summary>
/// Redis 不可用时的进程内锁降级实现（区分等待超时与锁有效期，并限制字典容量避免无限增长）
/// </summary>
public sealed class InMemoryDistributedLockService : IDistributedLockService
{
    private const int MaxEntries = 4096;
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(5);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Semaphores = new();

    public async Task<IDistributedLockHandle> LockAsync(
        string key,
        TimeSpan expiry,
        CancellationToken cancellationToken = default)
    {
        if (Semaphores.Count > MaxEntries)
        {
            foreach (var kv in Semaphores)
            {
                if (kv.Value.CurrentCount == 1)
                {
                    Semaphores.TryRemove(kv.Key, out _);
                }
            }
        }

        var semaphore = Semaphores.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        var waitTimeout = expiry < DefaultWait ? expiry : DefaultWait;
        var entered = await semaphore.WaitAsync(waitTimeout, cancellationToken);
        return new Handle(semaphore, entered);
    }

    private sealed class Handle(SemaphoreSlim semaphore, bool acquired) : IDistributedLockHandle
    {
        public bool Acquired { get; } = acquired;

        public ValueTask DisposeAsync()
        {
            if (Acquired)
            {
                semaphore.Release();
            }

            return ValueTask.CompletedTask;
        }
    }
}
