using System.ComponentModel.DataAnnotations;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Study.Dto;

public sealed class StudyQueryInput : PagedRequest
{
    public long? StudentId { get; set; }

    public long? CourseId { get; set; }

    /// <summary>按课次过滤（小程序签到页回填该节课已保存的反馈）</summary>
    public long? ScheduleId { get; set; }
}

public class CreateStudyRecordInput
{
    public long StudentId { get; set; }

    public long? ScheduleId { get; set; }

    public string? Summary { get; set; }

    public string? Performance { get; set; }

    public string? Weakness { get; set; }

    public string? NextPlan { get; set; }

    public int Rating { get; set; } = 3;

    public bool HasFlower { get; set; }

    public List<long> TagIds { get; set; } = [];
}

public sealed class UpdateStudyRecordInput : CreateStudyRecordInput
{
}

public sealed class StudyRecordDto
{
    public long Id { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public long TeacherId { get; set; }

    public string TeacherName { get; set; } = string.Empty;

    public long? ScheduleId { get; set; }

    public long? CourseId { get; set; }

    public string? CourseName { get; set; }

    public DateTime? ScheduleStartTime { get; set; }

    public DateTime? ScheduleEndTime { get; set; }

    public string? Summary { get; set; }

    public string? Performance { get; set; }

    public string? Weakness { get; set; }

    public string? NextPlan { get; set; }

    public int Rating { get; set; }

    public bool HasFlower { get; set; }

    public List<StudyTagDto> Tags { get; set; } = [];

    public DateTime CreatedTime { get; set; }
}

public sealed class StudyHistoryDto
{
    public long Id { get; set; }

    public long StudentId { get; set; }

    public long? ScheduleId { get; set; }

    public string? CourseName { get; set; }

    public DateTime? ScheduleStartTime { get; set; }

    public DateTime? ScheduleEndTime { get; set; }

    public string? Summary { get; set; }

    public string? Performance { get; set; }

    public string? Weakness { get; set; }

    public string? NextPlan { get; set; }

    public int Rating { get; set; }

    public bool HasFlower { get; set; }

    public string TeacherName { get; set; } = string.Empty;

    public DateTime CreatedTime { get; set; }
}

public sealed class StudyTagDto
{
    public long Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public int Type { get; set; }
}

public sealed class CreateStudyTagInput
{
    [Required(ErrorMessage = "请输入标签名称")]
    public string Name { get; set; } = string.Empty;

    public int Type { get; set; } = 1;
}

public sealed class WrongQuestionInput
{
    public long StudentId { get; set; }

    public long CourseId { get; set; }

    public long? SubmissionId { get; set; }

    [Required(ErrorMessage = "请输入题目")]
    public string Title { get; set; } = string.Empty;

    public string? Content { get; set; }

    public string? CorrectAnswer { get; set; }

    public string? ErrorReason { get; set; }

    public string? Analysis { get; set; }
}

public sealed class WrongQuestionDto
{
    public long Id { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public long CourseId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string? Content { get; set; }

    public string? CorrectAnswer { get; set; }

    public string? ErrorReason { get; set; }

    public string? Analysis { get; set; }

    public int Status { get; set; }

    public DateTime CreatedTime { get; set; }
}

public sealed class ClassRecordInput
{
    /// <summary>为哪些学生保存记录，空表示全部参与学生</summary>
    public List<long> StudentIds { get; set; } = [];

    public string? Summary { get; set; }

    public string? Performance { get; set; }

    public string? Weakness { get; set; }

    public string? NextPlan { get; set; }

    public int Rating { get; set; } = 3;

    public bool HasFlower { get; set; }
}
