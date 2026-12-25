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

public sealed class AppUpdateBroadcastInput
{
    /// <summary>本次发布唯一标识（如 2026.12.25-v1.8.0），用于防重推送；手动发送可留空</summary>
    public string? ReleaseKey { get; set; }

    /// <summary>更新内容（对应 thing1.DATA，最多 20 字）</summary>
    public string? Content { get; set; }

    /// <summary>温馨提示（对应 thing3.DATA，最多 20 字，留空自动填默认提示）</summary>
    public string? Tip { get; set; }

    /// <summary>是否由发版配置自动触发（为 true 且内容为空时静默跳过，不报错）</summary>
    public bool AutoTrigger { get; set; }
}

public sealed class AppUpdateBroadcastResultDto
{
    public bool AlreadySent { get; set; }

    public string ReleaseKey { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public string Tip { get; set; } = string.Empty;

    public int TargetCount { get; set; }

    public int SentCount { get; set; }

    public int FailedCount { get; set; }

    public DateTime? SentAt { get; set; }

    public string? Message { get; set; }
}

public sealed class AppUpdateBroadcastStatusDto
{
    public int SubscriberCount { get; set; }

    public string? TemplateId { get; set; }

    public string? LastReleaseKey { get; set; }

    public string? LastContent { get; set; }

    public string? LastTip { get; set; }

    public int LastTargetCount { get; set; }

    public int LastSentCount { get; set; }

    public int LastFailedCount { get; set; }

    public DateTime? LastSentAt { get; set; }

    public bool LastAutoTrigger { get; set; }

    /// <summary>当前生效的待发自动推送计划（新版正式版上线后任意首位用户打开即自动触发）</summary>
    public AppUpdatePendingPlanDto? PendingRelease { get; set; }
}

public sealed class AppUpdatePendingPlanInput
{
    /// <summary>微信公众平台正式发版版本号，例如 1.0.8 或 2026.12.25-v1.0.8</summary>
    public string? ReleaseKey { get; set; }

    /// <summary>更新内容（对应 thing1.DATA，最多 20 字）</summary>
    public string? Content { get; set; }

    /// <summary>温馨提示（对应 thing3.DATA，最多 20 字，留空默认「点击进入体验最新功能」）</summary>
    public string? Tip { get; set; }
}

public sealed class AppUpdatePendingPlanDto
{
    public long TaskId { get; set; }

    public string ReleaseKey { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public string Tip { get; set; } = string.Empty;

    public DateTime? CreatedAt { get; set; }
}

public sealed class AppUpdateCheckReleaseInput
{
    /// <summary>wx.getAccountInfoSync().miniProgram.version</summary>
    public string? ClientVersion { get; set; }

    /// <summary>wx.getAccountInfoSync().miniProgram.envVersion</summary>
    public string? EnvVersion { get; set; }
}

public sealed class AppUpdateCheckReleaseResultDto
{
    public bool Triggered { get; set; }

    public string? ReleaseKey { get; set; }

    public int SentCount { get; set; }

    public string? Message { get; set; }
}
