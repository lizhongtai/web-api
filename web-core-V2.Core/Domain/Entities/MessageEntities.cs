using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>站内消息（doc 7.37）</summary>
[SugarTable("MSG_MESSAGE")]
public class Message : EntityBase
{
    public long UserId { get; set; }

    public int Type { get; set; } = (int)MessageType.System;

    [SugarColumn(Length = 200)]
    public string Title { get; set; } = string.Empty;

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Content { get; set; }

    public int RelatedType { get; set; } = (int)Enums.RelatedType.None;

    public long? RelatedId { get; set; }

    public bool IsRead { get; set; }

    public DateTime? ReadTime { get; set; }
}

/// <summary>消息已读明细（doc 7.38）</summary>
[SugarTable("MSG_MESSAGE_READ")]
public class MessageRead : EntityBase
{
    public long MessageId { get; set; }

    public long UserId { get; set; }

    public DateTime ReadTime { get; set; }
}

/// <summary>
/// 通知公告（按角色广播的富文本通知）。
///
/// 设计说明：
/// - 通知本体只存一份（正文 HTML 即「发布时编辑的格式」，各端按同一份 HTML 渲染，保证格式一致）；
/// - 发布后按可见角色扇出到 MSG_MESSAGE（RelatedType=Notice、RelatedId=通知 Id），
///   这样消息中心、未读数、已读状态等既有能力无需改动即可复用；
/// - MSG_MESSAGE.Content 只放纯文本摘要，避免各端消息列表把 HTML 标签当文本显示。
/// </summary>
[SugarTable("MSG_NOTICE")]
public class Notice : EntityBase
{
    [SugarColumn(Length = 200)]
    public string Title { get; set; } = string.Empty;

    /// <summary>正文（富文本 HTML，发布即最终展示格式）</summary>
    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Content { get; set; }

    /// <summary>纯文本摘要（列表预览 + 站内信正文，由 HTML 剥离标签生成）</summary>
    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Summary { get; set; }

    /// <summary>可见角色（逗号分隔的 RoleCode，如 STUDENT,PARENT）</summary>
    [SugarColumn(Length = 200)]
    public string TargetRoles { get; set; } = string.Empty;

    /// <summary>发布人账号 Id（SYS_USER.Id）</summary>
    public long PublisherId { get; set; }

    /// <summary>发布人显示名（老师取真实姓名，管理员取昵称）</summary>
    [SugarColumn(Length = 100)]
    public string PublisherName { get; set; } = string.Empty;

    /// <summary>发布人角色 RoleCode（展示 + 权限追溯）</summary>
    [SugarColumn(Length = 50)]
    public string PublisherRole { get; set; } = string.Empty;

    /// <summary>是否置顶</summary>
    public bool IsTop { get; set; }

    /// <summary>发布时间（用于列表排序）</summary>
    public DateTime PublishTime { get; set; }

    /// <summary>状态：1 已发布 / 0 已撤回</summary>
    public int Status { get; set; } = (int)NoticeStatus.Published;

    /// <summary>实际接收人数（扇出后的站内信条数）</summary>
    public int ReceiverCount { get; set; }
}

/// <summary>订阅消息授权（doc 7.39）</summary>
[SugarTable("MSG_NOTIFICATION_SUBSCRIPTION")]
public class NotificationSubscription : EntityBase
{
    public long UserId { get; set; }

    [SugarColumn(Length = 100)]
    public string TemplateCode { get; set; } = string.Empty;

    [SugarColumn(Length = 100, IsNullable = true)]
    public string? OpenId { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    public DateTime? GrantedTime { get; set; }

    public DateTime? ExpireTime { get; set; }
}

/// <summary>提醒任务（doc 7.40）</summary>
[SugarTable("MSG_NOTIFICATION_TASK")]
public class NotificationTask : EntityBase
{
    public long UserId { get; set; }

    public long? ScheduleId { get; set; }

    [SugarColumn(Length = 100)]
    public string TemplateCode { get; set; } = string.Empty;

    public DateTime SendAt { get; set; }

    public int Status { get; set; } = (int)NotificationStatus.Pending;

    public int RetryCount { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? ErrorMessage { get; set; }

    public DateTime? SentAt { get; set; }
}

/// <summary>设备（doc 7.41）</summary>
[SugarTable("MSG_DEVICE")]
public class MessageDevice : EntityBase
{
    public long UserId { get; set; }

    [SugarColumn(Length = 50)]
    public string DeviceType { get; set; } = "WECHAT_MINI";

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? DeviceToken { get; set; }

    public DateTime? LastActiveTime { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}
