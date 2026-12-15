using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Teachers.Dto;

public sealed class TeacherQueryInput : PagedRequest
{
    public int? Status { get; set; }
}

public sealed class TeacherListDto
{
    public long Id { get; set; }

    public long UserId { get; set; }

    public string TeacherNo { get; set; } = string.Empty;

    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public string? Mobile { get; set; }

    public string? Introduction { get; set; }

    public int DefaultDuration { get; set; }

    public int Status { get; set; }

    public int StudentCount { get; set; }

    public int CourseCount { get; set; }

    public DateTime CreatedTime { get; set; }
}

public sealed class TeacherInput
{
    public long? UserId { get; set; }

    public string? TeacherNo { get; set; }

    [Required(ErrorMessage = "请输入老师姓名")]
    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; } = 1;

    public DateTime? Birthday { get; set; }

    public string? Mobile { get; set; }

    public string? Introduction { get; set; }

    public int DefaultDuration { get; set; } = 60;

    public int Status { get; set; } = 1;

    /// <summary>同时创建登录账号时使用</summary>
    public bool CreateAccount { get; set; }
}


