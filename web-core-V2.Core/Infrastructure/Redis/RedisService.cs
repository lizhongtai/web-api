using System.Text.Json;
using StackExchange.Redis;
using web_core_V2.Core.Common.Extensions;

namespace web_core_V2.Core.Infrastructure.Redis;

public interface IRedisService
{
    bool IsAvailable { get; }

    Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null);

    Task<string?> GetAsync(string key);

    Task<T?> GetAsync<T>(string key);

    Task<bool> SetObjectAsync<T>(string key, T value, TimeSpan? expiry = null);

    Task<bool> RemoveAsync(string key);

    Task<bool> ExistsAsync(string key);

    Task<bool> SetNotExistsAsync(string key, string value, TimeSpan expiry);

    Task<bool> ReleaseAsync(string key, string value);

    Task<long> IncrementAsync(string key, TimeSpan? expiry = null);
}

/// <summary>
/// Redis 服务：支持后台自动重连（AbortOnConnectFail=false）、原子 Lua 限流计数与释放锁、
/// 有界进程内降级缓存（防止内存泄漏）及统一 JSON 序列化配置。
/// </summary>
public sealed class RedisService : IRedisService, IDisposable
{
    private const int MaxMemoryEntries = 10_000;

    private static readonly LuaScript ReleaseLockScript = LuaScript.Prepare(
        "if redis.call('get', @key) == @value then return redis.call('del', @key) else return 0 end");

    private static readonly LuaScript IncrementWithFixedWindowScript = LuaScript.Prepare(
        "local v = redis.call('incr', @key) " +
        "if v == 1 or redis.call('ttl', @key) < 0 then redis.call('pexpire', @key, @ms) end " +
        "return v");

    private static readonly Dictionary<string, (string Value, DateTime? ExpireAt)> Memory = new();

    private readonly ConnectionMultiplexer? _connection;
    private readonly IDatabase? _database;

    public RedisService(IConfiguration configuration)
    {
        var enabled = configuration.GetValue<bool>("Redis:Enabled");
        var connectionString = configuration.GetValue<string>("Redis:ConnectionString");

        if (!enabled || string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        try
        {
            var options = ConfigurationOptions.Parse(connectionString);
            options.AbortOnConnectFail = false;
            options.ConnectRetry = Math.Max(options.ConnectRetry, 3);
            _connection = ConnectionMultiplexer.Connect(options);
            _database = _connection.GetDatabase();
        }
        catch
        {
            _connection = null;
            _database = null;
        }
    }

    public bool IsAvailable => _connection is { IsConnected: true } && _database is not null;

    public async Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null)
    {
        if (IsAvailable)
        {
            return await _database!.StringSetAsync(key, value, expiry);
        }

        lock (Memory)
        {
            EvictIfNeededLocked();
            Memory[key] = (value, expiry.HasValue ? DateTime.UtcNow.Add(expiry.Value) : null);
        }

        return true;
    }

    public async Task<string?> GetAsync(string key)
    {
        if (IsAvailable)
        {
            var redisValue = await _database!.StringGetAsync(key);
            return redisValue.HasValue ? redisValue.ToString() : null;
        }

        lock (Memory)
        {
            if (!Memory.TryGetValue(key, out var item))
            {
                return null;
            }

            if (item.ExpireAt.HasValue && item.ExpireAt.Value <= DateTime.UtcNow)
            {
                Memory.Remove(key);
                return null;
            }

            return item.Value;
        }
    }

    public async Task<T?> GetAsync<T>(string key)
    {
        var value = await GetAsync(key);
        return value is null ? default : JsonSerializer.Deserialize<T>(value, JsonDefaults.Options);
    }

    public Task<bool> SetObjectAsync<T>(string key, T value, TimeSpan? expiry = null)
        => SetAsync(key, JsonSerializer.Serialize(value, JsonDefaults.Options), expiry);

    public async Task<bool> RemoveAsync(string key)
    {
        if (IsAvailable)
        {
            return await _database!.KeyDeleteAsync(key);
        }

        lock (Memory)
        {
            return Memory.Remove(key);
        }
    }

    public async Task<bool> ExistsAsync(string key)
    {
        if (IsAvailable)
        {
            return await _database!.KeyExistsAsync(key);
        }

        lock (Memory)
        {
            if (!Memory.TryGetValue(key, out var item))
            {
                return false;
            }

            if (item.ExpireAt.HasValue && item.ExpireAt.Value <= DateTime.UtcNow)
            {
                Memory.Remove(key);
                return false;
            }

            return true;
        }
    }

    public async Task<bool> SetNotExistsAsync(string key, string value, TimeSpan expiry)
    {
        if (IsAvailable)
        {
            return await _database!.StringSetAsync(key, value, expiry, When.NotExists);
        }

        lock (Memory)
        {
            EvictIfNeededLocked();
            if (Memory.TryGetValue(key, out var existing) &&
                (!existing.ExpireAt.HasValue || existing.ExpireAt.Value > DateTime.UtcNow))
            {
                return false;
            }

            Memory[key] = (value, DateTime.UtcNow.Add(expiry));
            return true;
        }
    }

    public async Task<bool> ReleaseAsync(string key, string value)
    {
        if (IsAvailable)
        {
            var result = await _database!.ScriptEvaluateAsync(ReleaseLockScript, new { key = (RedisKey)key, value });
            return (long)result == 1;
        }

        lock (Memory)
        {
            if (!Memory.TryGetValue(key, out var existing) || existing.Value != value)
            {
                return false;
            }

            return Memory.Remove(key);
        }
    }

    public async Task<long> IncrementAsync(string key, TimeSpan? expiry = null)
    {
        if (IsAvailable)
        {
            if (expiry.HasValue)
            {
                var ms = Math.Max(1L, (long)expiry.Value.TotalMilliseconds);
                var result = await _database!.ScriptEvaluateAsync(
                    IncrementWithFixedWindowScript,
                    new { key = (RedisKey)key, ms });
                return (long)result;
            }

            return await _database!.StringIncrementAsync(key);
        }

        lock (Memory)
        {
            EvictIfNeededLocked();
            var now = DateTime.UtcNow;
            var current = 1L;
            DateTime? expireAt = expiry.HasValue ? now.Add(expiry.Value) : null;

            if (Memory.TryGetValue(key, out var existing))
            {
                if (!existing.ExpireAt.HasValue || existing.ExpireAt.Value > now)
                {
                    if (long.TryParse(existing.Value, out var parsed))
                    {
                        current = parsed + 1;
                    }

                    // 固定窗口：已有未过期窗口时沿用原过期时间，不重置窗口
                    expireAt = existing.ExpireAt ?? expireAt;
                }
            }

            Memory[key] = (current.ToString(), expireAt);
            return current;
        }
    }

    private static void EvictIfNeededLocked()
    {
        if (Memory.Count < MaxMemoryEntries)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var expiredKeys = Memory
            .Where(kv => kv.Value.ExpireAt.HasValue && kv.Value.ExpireAt.Value <= now)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var k in expiredKeys)
        {
            Memory.Remove(k);
        }

        if (Memory.Count >= MaxMemoryEntries)
        {
            var toDrop = Memory.Keys.Take(Memory.Count / 5).ToList();
            foreach (var k in toDrop)
            {
                Memory.Remove(k);
            }
        }
    }

    public void Dispose() => _connection?.Dispose();
}
