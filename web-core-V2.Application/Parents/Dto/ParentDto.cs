using System.ComponentModel.DataAnnotations;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Parents.Dto;

public sealed class ParentListDto
{
    public long Id { get; set; }

    public long UserId { get; set; }

    public string RealName { get; set; } = string.Empty;

    public string? Mobile { get; set; }

    public string? RelationDefault { get; set; }

    public int StudentCount { get; set; }

    /// <summary>已绑定孩子列表（用于管理后台列表与绑定弹窗直接带出）</summary>
    public List<ParentBoundStudentDto> Students { get; set; } = [];

    public DateTime CreatedTime { get; set; }
}

public sealed class ParentBoundStudentDto
{
    public long StudentId { get; set; }

    public string StudentNo { get; set; } = string.Empty;

    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public string? AvatarUrl { get; set; }

    public string? Grade { get; set; }

    public string? SchoolName { get; set; }

    public string? Mobile { get; set; }

    public string Relation { get; set; } = string.Empty;

    public bool IsDefault { get; set; }
}

public sealed class ParentInput
{
    public long? UserId { get; set; }

    [Required(ErrorMessage = "请输入家长姓名")]
    public string RealName { get; set; } = string.Empty;

    /// <summary>
    /// 手机号：新建家长账号时**必填**——它同时是小程序登录账号（账号=手机号，默认密码 TeacherHub@2026）。
    /// 留空会导致「家长创建了却登不进小程序」（2026-10-15 实际踩坑）。
    /// 仅当显式指定 UserId（绑定已有账号）时才允许为空。
    /// </summary>
    public string? Mobile { get; set; }

    public string? RelationDefault { get; set; }

    public string? Remark { get; set; }

    /// <summary>创建时一并绑定的学生</summary>
    public List<long> StudentIds { get; set; } = [];
}

public sealed class BindStudentInput
{
    public long StudentId { get; set; }

    public string? Relation { get; set; }

    public bool IsDefault { get; set; }
}

public sealed class MyChildDto
{
    public long StudentId { get; set; }

    public string RealName { get; set; } = string.Empty;

    public string? Grade { get; set; }

    public string Relation { get; set; } = string.Empty;

    public decimal RemainingHours { get; set; }
}

public sealed class ParentConfirmQueryInput : PagedRequest
{
    /// <summary>不传 = 全部（Pending 优先展示由前端 tab 处理）；传 1 = 只看待确认</summary>
    public int? Status { get; set; }
}

public sealed class ParentConfirmHandleInput
{
    public bool Approved { get; set; }

    /// <summary>处理备注（拒绝时建议填写原因）</summary>
    public string? Remark { get; set; }
}

public sealed class ParentConfirmListDto
{
    public long Id { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public int BizType { get; set; }

    public string BizTypeName { get; set; } = string.Empty;

    public long BizId { get; set; }

    public string Summary { get; set; } = string.Empty;

    /// <summary>申请附言：作业完成备注 / 请假原因</summary>
    public string? Payload { get; set; }

    public int Status { get; set; }

    public string StatusName { get; set; } = string.Empty;

    public DateTime CreatedTime { get; set; }

    public DateTime? HandledTime { get; set; }

    public string? ResultRemark { get; set; }

    /// <summary>业务上下文：作业标题（HomeworkComplete 时有值）</summary>
    public string? HomeworkTitle { get; set; }

    /// <summary>业务上下文：上课时间（LeaveRequest 时有值）</summary>
    public DateTime? ScheduleStart { get; set; }
}


