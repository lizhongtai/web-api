using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Notices.Dto;

public sealed class NoticeQueryInput : PagedRequest
{
    /// <summary>按可见角色筛选（管理端；控制该角色可见的通知）</summary>
    public string? TargetRole { get; set; }

    /// <summary>仅看我发布的（老师端默认只看自己发布的）</summary>
    public bool? MineOnly { get; set; }
}

public sealed class PublishNoticeInput
{
    public string Title { get; set; } = string.Empty;

    /// <summary>富文本正文（HTML）</summary>
    public string? Content { get; set; }

    /// <summary>可见角色：STUDENT / PARENT / TEACHER</summary>
    public List<string> TargetRoles { get; set; } = [];

    public bool IsTop { get; set; }
}

/// <summary>发布之后改置顶（各端列表顺序的唯一开关）</summary>
public sealed class SetNoticeTopInput
{
    public bool IsTop { get; set; }
}

public sealed class NoticeAudienceOptionDto
{
    public string RoleCode { get; set; } = string.Empty;

    public string RoleName { get; set; } = string.Empty;

    /// <summary>可见端说明（前端卡片副标题）</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>当前登录人是否有权把通知投给该角色</summary>
    public bool Allowed { get; set; }

    /// <summary>是否默认勾选</summary>
    public bool DefaultSelected { get; set; }
}

public sealed class NoticeDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>富文本正文（HTML，各端按同一份渲染以保证格式一致）</summary>
    public string? Content { get; set; }

    /// <summary>纯文本摘要（列表预览）</summary>
    public string? Summary { get; set; }

    public List<string> TargetRoles { get; set; } = [];

    /// <summary>可见范围中文，如「学生、家长」</summary>
    public string TargetRoleText { get; set; } = string.Empty;

    public long PublisherId { get; set; }

    public string PublisherName { get; set; } = string.Empty;

    public string PublisherRole { get; set; } = string.Empty;

    /// <summary>发布人身份中文，如「超级管理员」「教师」</summary>
    public string PublisherRoleName { get; set; } = string.Empty;

    public bool IsTop { get; set; }

    public int Status { get; set; }

    public string StatusName { get; set; } = string.Empty;

    public int ReceiverCount { get; set; }

    public DateTime PublishTime { get; set; }

    public DateTime CreatedTime { get; set; }

    public bool CanDelete { get; set; }

    /// <summary>当前登录人是否是该通知的目标受众</summary>
    public bool IsForMe { get; set; }
}
