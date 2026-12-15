using System.Text.Json;
using web_core_V2.Core.Common.Extensions;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Core.Infrastructure.Support;

public interface IEventOutboxWriter
{
    /// <summary>
    /// 在业务事务内写入发件箱（doc 11），事务提交后由 OutboxWorker 推送 SignalR
    /// </summary>
    Task WriteAsync(RealtimeEvent evt, string? aggregateType = null);
}

public sealed class EventOutboxWriter(IRepository<EventOutbox> outboxRepo) : IEventOutboxWriter
{
    public Task WriteAsync(RealtimeEvent evt, string? aggregateType = null)
        => outboxRepo.InsertAsync(new EventOutbox
        {
            TenantId = evt.TenantId,
            EventId = evt.EventId,
            EventType = evt.EventType,
            AggregateType = aggregateType ?? evt.TargetType,
            AggregateId = evt.TargetId,
            Payload = JsonSerializer.Serialize(evt, JsonDefaults.Options),
            Status = (int)OutboxStatus.Pending,
            CreatedTime = DateTime.UtcNow
        });
}

/// <summary>未启用 Outbox 时的空实现（单元测试 / 轻量部署）</summary>
public sealed class NullEventOutboxWriter : IEventOutboxWriter
{
    public Task WriteAsync(RealtimeEvent evt, string? aggregateType = null) => Task.CompletedTask;
}
