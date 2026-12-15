namespace web_core_V2.Application.Export.Dto;

public sealed class ExportRequestInput
{
    /// <summary>ATTENDANCE / HOMEWORK / STUDENT / SCHEDULE</summary>
    public string BusinessType { get; set; } = "ATTENDANCE";

    public DateTime? From { get; set; }

    public DateTime? To { get; set; }

    public long? StudentId { get; set; }

    public long? CourseId { get; set; }
}

public sealed class ExportTaskDto
{
    public long Id { get; set; }

    public string BusinessType { get; set; } = string.Empty;

    public int Status { get; set; }

    public string? FileName { get; set; }

    public string? FileUrl { get; set; }

    public int RowCount { get; set; }

    public DateTime? FinishedTime { get; set; }

    public string? ErrorMessage { get; set; }

    public DateTime CreatedTime { get; set; }
}
