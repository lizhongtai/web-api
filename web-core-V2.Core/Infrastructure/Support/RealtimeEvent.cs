namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// SignalR 事件类型（doc 9.3）
/// </summary>
public static class RealtimeEventTypes
{
    public const string ScheduleCreated = "ScheduleCreated";
    public const string ScheduleUpdated = "ScheduleUpdated";
    public const string ScheduleRescheduled = "ScheduleRescheduled";
    public const string ScheduleCancelled = "ScheduleCancelled";

    public const string AttendanceSigned = "AttendanceSigned";
    public const string AttendanceUpdated = "AttendanceUpdated";
    public const string AttendanceCompleted = "AttendanceCompleted";

    public const string HomeworkAssigned = "HomeworkAssigned";
    public const string HomeworkSubmitted = "HomeworkSubmitted";
    public const string HomeworkReviewed = "HomeworkReviewed";

    public const string LeaveRequested = "LeaveRequested";
    public const string LeaveApproved = "LeaveApproved";
    public const string LeaveRejected = "LeaveRejected";

    public const string ReportGenerated = "ReportGenerated";
    public const string MessageCreated = "MessageCreated";
}

/// <summary>
/// 实时事件路由：由服务端写入 Outbox 时使用，禁止客户端自行声明 Group（doc 9.2）
/// </summary>
public sealed class RealtimeRouting
{
    public List<long> UserIds { get; set; } = [];

    public List<long> TeacherIds { get; set; } = [];

    public List<long> StudentIds { get; set; } = [];

    public List<long> ParentIds { get; set; } = [];

    public long? ScheduleId { get; set; }

    /// <summary>是否广播到整个租户（管理后台大屏）</summary>
    public bool Tenant { get; set; }
}

/// <summary>
/// 统一事件模型（EventId 保留完整 32 位 GUID，避免高并发截断碰撞）
/// </summary>
public sealed class RealtimeEvent
{
    public string EventId { get; set; } = $"evt_{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}";

    public string EventType { get; set; } = string.Empty;

    public DateTime OccurredAt { get; set; } = DateTime.UtcNow;

    public long TenantId { get; set; }

    public string TargetType { get; set; } = string.Empty;

    public long? TargetId { get; set; }

    public object? Payload { get; set; }

    public RealtimeRouting Routing { get; set; } = new();

    public static RealtimeEvent Create(
        long tenantId,
        string eventType,
        string targetType,
        long? targetId,
        object? payload = null)
        => new()
        {
            TenantId = tenantId,
            EventType = eventType,
            TargetType = targetType,
            TargetId = targetId,
            Payload = payload
        };
}
