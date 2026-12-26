using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using web_core_V2.Application.Study;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Students.Dto;

public sealed class StudentQueryInput : PagedRequest
{
    public long? CourseId { get; set; }

    public string? Grade { get; set; }

    public int? Status { get; set; }
}

public sealed class StudentSimpleDto
{
    public long Id { get; set; }

    public string StudentNo { get; set; } = string.Empty;

    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public string? AvatarUrl { get; set; }

    public string? Grade { get; set; }

    public string? SchoolName { get; set; }

    public string? Mobile { get; set; }
}

public class StudentListDto
{
    public long Id { get; set; }

    public string StudentNo { get; set; } = string.Empty;

    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public string? Mobile { get; set; }

    public string? SchoolName { get; set; }

    public string? Grade { get; set; }

    public int Status { get; set; }

    /// <summary>绑定的微信用户 Id（未绑定为 null）</summary>
    public long? UserId { get; set; }

    /// <summary>
    /// 是否已绑定微信。
    /// 注意：该值由 UserId 在内存中计算，不要在 Select 投影里写 `x.UserId != null` —
    /// T-SQL 不允许在 SELECT 列表投影谓词，SqlSugar 会生成非法的 `[UserId] IS NOT NULL`。
    /// </summary>
    public bool Bound { get; set; }

    public decimal? RemainingHours { get; set; }

    /// <summary>
    /// 家长列展示文案：最多两位，斜杠分隔。
    /// 规则：有父亲/母亲时优先显示这两位；否则在已绑定家长中随机取两位。
    /// </summary>
    public string Parents { get; set; } = string.Empty;

    /// <summary>结构化关联家长列表（含精确关系「父亲 / 母亲 / 监护人」、手机号、头像），供前端头像名片展示</summary>
    public List<StudentParentDto> ParentList { get; set; } = [];

    public DateTime CreatedTime { get; set; }
}

public sealed class StudentParentDto
{
    public long ParentId { get; set; }

    public string RealName { get; set; } = string.Empty;

    public string? Mobile { get; set; }

    /// <summary>与学生关系（取自绑定记录，如「父亲」「母亲」）</summary>
    public string Relation { get; set; } = string.Empty;

    public bool IsDefault { get; set; }

    public string? Remark { get; set; }

    /// <summary>家长是否已绑定微信（BIZ_PARENT.UserId 有值，内存中计算，见 StudentService）</summary>
    public bool WechatBound { get; set; }

    /// <summary>家长头像（取绑定微信用户的 SYS_USER.AvatarUrl）</summary>
    public string? AvatarUrl { get; set; }

    /// <summary>家长微信用户 Id（仅用于内存计算 WechatBound，不出参；
    /// 同 StudentListDto.Bound 的教训——SQL 投影中不能写谓词，先取值回内存再算）</summary>
    [JsonIgnore]
    public long UserId { get; set; }
}

public sealed class StudentDetailDto : StudentListDto
{
    public DateTime? Birthday { get; set; }

    public string? LearningGoal { get; set; }

    public string? Remark { get; set; }

    /// <summary>
    /// 学员头像（取绑定微信用户的 SYS_USER.AvatarUrl）。
    /// 档案页要把它放进拍立得相框；为空时前端回退姓名首字。
    /// </summary>
    public string? AvatarUrl { get; set; }

    // UserId 继承自 StudentListDto（同一语义、同一类型），此处不再重复声明，
    // 避免 CS0108「隐藏继承的成员」警告。

    public List<StudentCourseDto> Courses { get; set; } = [];

    /// <summary>绑定的家长列表（无家长为空列表，不输出 null）</summary>
    public List<StudentParentDto> Parents { get; set; } = [];
}

public sealed class StudentCourseDto
{
    public long CourseId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public string? Subject { get; set; }

    public string? TeacherName { get; set; }

    public decimal RemainingHours { get; set; }

    /// <summary>该课程的课时账户总量（未开账户时为 0，前端据此不画进度条）</summary>
    public decimal TotalHours { get; set; }

    /// <summary>已用课时 = 总量 − 剩余 − 冻结，由服务端算好，避免前端各算各的</summary>
    public decimal UsedHours { get; set; }
}

public class CreateStudentInput
{
    public string? StudentNo { get; set; }

    [Required(ErrorMessage = "请输入学生姓名")]
    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public DateTime? Birthday { get; set; }

    public string? Mobile { get; set; }

    public string? SchoolName { get; set; }

    public string? Grade { get; set; }

    public string? LearningGoal { get; set; }

    public string? Remark { get; set; }
}

public sealed class UpdateStudentInput : CreateStudentInput
{
    public int Status { get; set; } = 1;
}

public sealed class BindWechatInput
{
    [Required(ErrorMessage = "缺少微信登录 code")]
    public string Code { get; set; } = string.Empty;
}




public sealed class StudentHistoryDto
{
    public long BusinessId { get; set; }

    public string Title { get; set; } = string.Empty;

    public int Status { get; set; }

    public DateTime StartTime { get; set; }

    public DateTime? EndTime { get; set; }

    public DateTime Time { get; set; }

    /// <summary>真实签到时间（仅考勤记录返回，未签到为 null）</summary>
    public DateTime? SignInTime { get; set; }

    public string TimeLabel => (StartTime.Kind == DateTimeKind.Utc ? StartTime : DateTime.SpecifyKind(StartTime, DateTimeKind.Utc)).AddHours(8).ToString("yyyy-MM-dd HH:mm");
}
