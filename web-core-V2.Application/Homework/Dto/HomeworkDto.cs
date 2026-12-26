using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Homeworks.Dto;

public sealed class HomeworkQueryInput : PagedRequest
{
    public long? CourseId { get; set; }

    public long? StudentId { get; set; }

    public int? Status { get; set; }
}

public sealed class HomeworkInput
{
    [Required(ErrorMessage = "请输入作业标题")]
    public string Title { get; set; } = string.Empty;

    public string? Content { get; set; }

    public long CourseId { get; set; }

    public long? ScheduleId { get; set; }

    public DateTime? Deadline { get; set; }

    public bool ScoreEnabled { get; set; }

    public decimal? MaxScore { get; set; }

    /// <summary>课次名单里本次不发的人（布置时取消勾选）；不在名单里的 Id 自动忽略</summary>
    public List<long> ExcludeStudentIds { get; set; } = [];

    /// <summary>作业附件文件 Id 列表（老师上传的文档/图片/音视频等）</summary>
    public List<long>? FileIds { get; set; }
}

public sealed class AssignInput
{
    public List<long> StudentIds { get; set; } = [];

    public DateTime? Deadline { get; set; }
}

public sealed class SubmitInput
{
    /// <summary>家长代孩子提交时指定学生 Id（学生本人提交不需要传）</summary>
    public long? StudentId { get; set; }

    /// <summary>提交内容（文本答案 / 线下完成备注）</summary>
    public string? Content { get; set; }

    /// <summary>附件文件 Id 列表（doc 26），仅允许挂本人在本租户下上传的文件</summary>
    public List<long> FileIds { get; set; } = [];
}

public sealed class HomeworkCompleteInput
{
    /// <summary>家长必传（当前孩子）；学生本人不需要传</summary>
    public long? StudentId { get; set; }

    /// <summary>完成备注（选填）</summary>
    public string? Remark { get; set; }
}

/// <summary>标记完成结果：Completed=false 表示已建立父母确认单、等父母同意后才真正完成</summary>
public sealed class CompleteResultDto
{
    public bool Completed { get; set; }

    public long? ConfirmationId { get; set; }

    public string Message { get; set; } = string.Empty;
}

public sealed class ReviewInput
{
    public decimal? Score { get; set; }

    public string? Comment { get; set; }

    /// <summary>老师手写签阅图（PNG DataURL，选填）</summary>
    public string? SignatureData { get; set; }

    /// <summary>是否赠送小红花</summary>
    public bool HasFlower { get; set; }

    /// <summary>未线上提交时是否按「线下提交」补建记录并批改</summary>
    public bool OfflineSubmitted { get; set; }
}

public class HomeworkListDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public long CourseId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public DateTime? Deadline { get; set; }

    public int Status { get; set; }

    public int SubmittedCount { get; set; }

    /// <summary>已批改份数（列表票根的「待批 n」= 已交 − 已批）</summary>
    public int ReviewedCount { get; set; }

    public int StudentCount { get; set; }

    public DateTime CreatedTime { get; set; }

    public long? ScheduleId { get; set; }

    /// <summary>关联课次上课开始时间</summary>
    public DateTime? ScheduleStartTime { get; set; }

    /// <summary>关联课次上课结束时间</summary>
    public DateTime? ScheduleEndTime { get; set; }

    /// <summary>关联课次上课老师姓名</summary>
    public string? ScheduleTeacherName { get; set; }

    public bool ScoreEnabled { get; set; }

    public decimal? MaxScore { get; set; }

    /// <summary>正文纯文本摘要（清洗 HTML 标签后截断至 60 字）</summary>
    public string? ContentPreview { get; set; }

    /// <summary>老师布置的示范资料附件数量</summary>
    public int FileCount { get; set; }

    /// <summary>布置老师姓名</summary>
    public string? TeacherName { get; set; }

    /// <summary>迟交人数（老师/管理员视角）</summary>
    public int LateCount { get; set; }

    /// <summary>最多前 3 位未交学员姓名（老师/管理员视角）</summary>
    public List<string> UnSubmittedNames { get; set; } = [];

    /// <summary>全班学员提交状态预览列表（老师/管理员视角，供卡片分阵营头像条与小弹窗使用）</summary>
    public List<HomeworkStudentPreviewDto> StudentPreviews { get; set; } = [];

    /// <summary>当前学生提交时间</summary>
    public DateTime? MySubmitTime { get; set; }

    /// <summary>当前学生是否迟交</summary>
    public bool MyIsLate { get; set; }

    /// <summary>当前学生得分/星级</summary>
    public decimal? MyScore { get; set; }

    /// <summary>当前学生是否获得小红花</summary>
    public bool MyHasFlower { get; set; }

    /// <summary>当前学生收到的老师评语纯文本摘要（清洗 HTML 后截断至 60 字）</summary>
    public string? MyComment { get; set; }

    /// <summary>当前学生作业批阅时间</summary>
    public DateTime? MyReviewedTime { get; set; }

    /// <summary>当前学生作业批阅老师姓名</summary>
    public string? MyTeacherName { get; set; }

    /// <summary>当前学生视角的完成状态</summary>
    public int? MyStatus { get; set; }

    /// <summary>当前学生视角的确认单状态（1=待父母确认；父母确认流程引入）</summary>
    public int? MyConfirmStatus { get; set; }
}

public sealed class HomeworkDetailDto : HomeworkListDto
{
    public string? Content { get; set; }

    /// <summary>老师布置作业时上传的附件资料</summary>
    public List<SubmissionFileDto> Files { get; set; } = [];

    public List<HomeworkStudentDto> Students { get; set; } = [];

    /// <summary>学生/家长视角：本人（孩子）的提交记录（含附件，供回显）</summary>
    public SubmissionDto? MySubmission { get; set; }
}

public sealed class HomeworkStudentDto
{
    public long StudentId { get; set; }

    public string RealName { get; set; } = string.Empty;

    public int Status { get; set; }

    public DateTime? Deadline { get; set; }

    public long? SubmissionId { get; set; }

    public decimal? Score { get; set; }

    /// <summary>是否获得小红花</summary>
    public bool HasFlower { get; set; }

    /// <summary>是否迟交/补交</summary>
    public bool IsLate { get; set; }

    /// <summary>完成时间（= Submission.SubmitTime）</summary>
    public DateTime? CompletedTime { get; set; }

    /// <summary>完成备注（= Submission.Content，作业线下完成后选填）</summary>
    public string? Remark { get; set; }

    /// <summary>是否由老师按「线下提交」登记</summary>
    public bool IsOffline { get; set; }
}

public sealed class SubmissionDto
{
    public long Id { get; set; }

    public long HomeworkStudentId { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public string? Content { get; set; }

    public DateTime SubmitTime { get; set; }

    public int Status { get; set; }

    public decimal? Score { get; set; }

    public bool IsLate { get; set; }

    public string? Comment { get; set; }

    /// <summary>老师手写签阅图（PNG DataURL）</summary>
    public string? SignatureData { get; set; }

    /// <summary>是否获得小红花</summary>
    public bool HasFlower { get; set; }

    /// <summary>批改老师姓名</summary>
    public string? TeacherName { get; set; }

    /// <summary>批改时间</summary>
    public DateTime? ReviewedTime { get; set; }

    /// <summary>是否由老师按「线下提交」登记</summary>
    public bool IsOffline { get; set; }

    public List<SubmissionFileDto> Files { get; set; } = [];
}

public sealed class SubmissionFileDto
{
    public long Id { get; set; }

    public string FileName { get; set; } = string.Empty;

    public string FileUrl { get; set; } = string.Empty;

    /// <summary>可直接展示的地址（MinIO=带签名临时 URL）</summary>
    public string ViewUrl { get; set; } = string.Empty;

    public string? MimeType { get; set; }

    public long Size { get; set; }
}

public sealed class HomeworkStudentPreviewDto
{
    public long StudentId { get; set; }

    public string RealName { get; set; } = string.Empty;

    public string? AvatarUrl { get; set; }

    /// <summary>状态：1=未交，2=已交待批，3=已批改</summary>
    public int Status { get; set; }

    public bool IsLate { get; set; }

    /// <summary>最近一次提交时间（未提交为 null）</summary>
    public DateTime? SubmitTime { get; set; }
}
