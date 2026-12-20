using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Messages.Dto;

public sealed class MessageQueryInput : PagedRequest
{
    public int? Type { get; set; }

    public bool? IsRead { get; set; }
}

public sealed class MessageDto
{
    public long Id { get; set; }

    public int Type { get; set; }

    /// <summary>消息类型名。与 TypeLabel 一样返回中文 —— 前端用 `typeLabel || typeName` 取值，
    /// 只要有一个漏成英文枚举名（System / Notice…）就会直接显示在消息列表上。</summary>
    public string TypeName => EnumDisplay.MessageTypeText(Type);

    /// <summary>消息类型中文名（各端直接展示，避免出现 System / Notice 这类英文枚举名）</summary>
    public string TypeLabel => ((MessageType)Type) switch
    {
        MessageType.System => "系统消息",
        MessageType.ScheduleChange => "课程变更",
        MessageType.Homework => "作业",
        MessageType.Attendance => "考勤",
        MessageType.Study => "学习记录",
        MessageType.Leave => "请假",
        MessageType.Notice => "通知公告",
        _ => "消息"
    };

    public string Title { get; set; } = string.Empty;

    public string? Content { get; set; }

    /// <summary>出处（各端直接展示）。站内信没有发布人列，一律由后端流程自动产生，
    /// 因此报到「系统自动 · 单据类型」这一层；公告的真人发布人在 NoticeDto 上。</summary>
    public string SourceText
    {
        get
        {
            var doc = EnumDisplay.RelatedTypeText(RelatedType);
            return doc.Length == 0 ? "系统自动" : "系统自动 · " + doc;
        }
    }

    public int RelatedType { get; set; }

    public long? RelatedId { get; set; }

    public bool IsRead { get; set; }

    public DateTime? ReadTime { get; set; }

    public DateTime CreatedTime { get; set; }
}

public sealed class SubscriptionInput
{
    public List<string> TemplateCodes { get; set; } = [];

    /// <summary>可选微信小程序 wx.login() code，用于顺带补绑 OpenId</summary>
    public string? WxCode { get; set; }
}

public sealed class WeChatTestPushResultDto
{
    public bool Success { get; set; }

    public bool HasOpenId { get; set; }

    public int ErrorCode { get; set; }

    public string Message { get; set; } = string.Empty;
}

public sealed class SubscriptionDto
{
    public string TemplateCode { get; set; } = string.Empty;

    /// <summary>微信真实订阅模板 ID（供小程序调用 wx.requestSubscribeMessage）</summary>
    public string? WeChatTemplateId { get; set; }

    /// <summary>模板中文名（小程序展示用，避免页面上出现英文模板码）</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>模板说明（小程序展示用）</summary>
    public string Description { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    public DateTime? GrantedTime { get; set; }

    public DateTime? ExpireTime { get; set; }
}
