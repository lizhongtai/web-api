using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>
/// 事件发件箱（doc 11）：业务事务内同时写入，由后台 Worker 推送 SignalR，
/// 避免“数据库提交成功但实时事件丢失”。
/// </summary>
[SugarTable("SYS_EVENT_OUTBOX")]
public class EventOutbox : EntityBase
{
    [SugarColumn(Length = 100)]
    public string EventId { get; set; } = string.Empty;

    [SugarColumn(Length = 100)]
    public string EventType { get; set; } = string.Empty;

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? AggregateType { get; set; }

    public long? AggregateId { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Payload { get; set; }

    public int Status { get; set; } = (int)OutboxStatus.Pending;

    public int RetryCount { get; set; }

    public DateTime? ProcessedTime { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? ErrorMessage { get; set; }
}

/// <summary>异步导出任务（doc 18）</summary>
[SugarTable("SYS_EXPORT_TASK")]
public class ExportTask : EntityBase
{
    [SugarColumn(Length = 50)]
    public string BusinessType { get; set; } = "ATTENDANCE";

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Parameters { get; set; }

    public int Status { get; set; } = (int)ExportStatus.Pending;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? FileName { get; set; }

    [SugarColumn(Length = 1000, IsNullable = true)]
    public string? FileUrl { get; set; }

    public int RowCount { get; set; }

    public DateTime? FinishedTime { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? ErrorMessage { get; set; }

    public long RequestUserId { get; set; }
}
