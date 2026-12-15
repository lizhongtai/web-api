using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Export.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Storage;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Export;

/// <summary>异步导出服务（doc 18）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class ExportAppService : IExportAppService, IDynamicApiController, IScoped
{
    private readonly IStorageService _storage;
    private readonly IMessageWriter _messageWriter;

    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<ExportTask> _exportTaskRepo;
    private readonly IRepository<FileResource> _fileResourceRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo;

    public ExportAppService(
        IStorageService storage,
        IMessageWriter messageWriter,
        IRepository<Attendance> attendanceRepo,
        IRepository<ExportTask> exportTaskRepo,
        IRepository<FileResource> fileResourceRepo,
        IRepository<HomeworkStudent> homeworkStudentRepo)
    {
        _attendanceRepo = attendanceRepo;
        _exportTaskRepo = exportTaskRepo;
        _fileResourceRepo = fileResourceRepo;
        _homeworkStudentRepo = homeworkStudentRepo;

        _storage = storage;
        _messageWriter = messageWriter;
    }

    [Route("/api/export/attendance")]
    [HttpPost]
    public Task<long> RequestAttendanceAsync([FromBody] ExportRequestInput input)
    {
        input.BusinessType = "ATTENDANCE";
        return RequestAsync(input);
    }

    [Route("/api/export/homework")]
    [HttpPost]
    public Task<long> RequestHomeworkAsync([FromBody] ExportRequestInput input)
    {
        input.BusinessType = "HOMEWORK";
        return RequestAsync(input);
    }

    private sealed class ExportTaskPayload
    {
        public ExportRequestInput Input { get; set; } = new();
        public long? TeacherId { get; set; }
    }

    [NonAction]
    public async Task<long> RequestAsync(ExportRequestInput input)
    {
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            throw BusinessException.Forbidden("仅老师或管理员可发起数据导出");
        }

        var payload = new ExportTaskPayload
        {
            Input = input,
            TeacherId = isAdmin ? null : CurrentUser.GetTeacherId()
        };

        var entity = new ExportTask
        {
            TenantId = CurrentUser.TenantId,
            BusinessType = input.BusinessType.ToUpperInvariant(),
            Parameters = global::System.Text.Json.JsonSerializer.Serialize(payload),
            Status = (int)ExportStatus.Pending,
            RequestUserId = CurrentUser.UserId,
            CreatedTime = DateTime.UtcNow
        };

        entity.Id = await _exportTaskRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();
        return entity.Id;
    }

    /// <summary>由 Hangfire 后台任务调用：生成 CSV 并上传存储</summary>
    [NonAction]
    public async Task ProcessAsync(long taskId)
    {
        var task = await _exportTaskRepo.AsQueryable()
            .Where(x => x.Id == taskId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("导出任务不存在");

        var pending = (int)ExportStatus.Pending;
        var running = (int)ExportStatus.Running;

        var claimed = await _exportTaskRepo.Updateable()
            .SetColumns(x => x.Status == running)
            .Where(x => x.Id == taskId && x.Status == pending)
            .ExecuteCommandAsync();

        if (claimed == 0)
        {
            return;
        }

        try
        {
            ExportRequestInput input;
            long? scopedTeacherId = null;

            if (string.IsNullOrWhiteSpace(task.Parameters))
            {
                input = new ExportRequestInput { BusinessType = task.BusinessType };
            }
            else if (task.Parameters.Contains("\"Input\""))
            {
                var payload = global::System.Text.Json.JsonSerializer.Deserialize<ExportTaskPayload>(task.Parameters);
                input = payload?.Input ?? new ExportRequestInput { BusinessType = task.BusinessType };
                scopedTeacherId = payload?.TeacherId;
            }
            else
            {
                input = global::System.Text.Json.JsonSerializer.Deserialize<ExportRequestInput>(task.Parameters) ?? new ExportRequestInput { BusinessType = task.BusinessType };
            }

            if (string.IsNullOrWhiteSpace(input.BusinessType))
            {
                input.BusinessType = task.BusinessType;
            }

            var (fileName, csv, rowCount) = await BuildCsvAsync(task.TenantId, input, scopedTeacherId);

            await using var stream = new MemoryStream();
            await using var writer = new StreamWriter(stream, new global::System.Text.UTF8Encoding(true));
            await writer.WriteAsync(csv);
            await writer.FlushAsync();
            stream.Position = 0;

            var resource = await _storage.SaveAsync(stream, fileName, "text/csv", task.TenantId, task.RequestUserId);
            await _fileResourceRepo.Insertable(resource).ExecuteCommandAsync();

            var downloadUrl = !string.IsNullOrWhiteSpace(resource.FileKey)
                ? (await _storage.PresignGetAsync(resource.FileKey) ?? resource.FileUrl)
                : resource.FileUrl;
            var finishedAt = DateTime.UtcNow;
            var success = (int)ExportStatus.Success;

            await _exportTaskRepo.Updateable()
                .SetColumns(x => x.Status == success)
                .SetColumns(x => x.FileName == fileName)
                .SetColumns(x => x.FileUrl == downloadUrl)
                .SetColumns(x => x.RowCount == rowCount)
                .SetColumns(x => x.FinishedTime == finishedAt)
                .Where(x => x.Id == taskId)
                .ExecuteCommandAsync();

            await _messageWriter.SendAsync(
                task.TenantId,
                task.RequestUserId,
                MessageType.System,
                "导出完成",
                $"《{fileName}》已生成，共 {rowCount} 行，可前往消息中心下载。",
                RelatedType.None,
                taskId);
        }
        catch (Exception ex)
        {
            var failed = (int)ExportStatus.Failed;
            var failedAt = DateTime.UtcNow;
            await _exportTaskRepo.Updateable()
                .SetColumns(x => x.Status == failed)
                .SetColumns(x => x.ErrorMessage == ex.Message)
                .SetColumns(x => x.FinishedTime == failedAt)
                .Where(x => x.Id == taskId)
                .ExecuteCommandAsync();
        }
    }

    [Route("/api/export/tasks")]
    [HttpGet]
    public async Task<PagedResult<ExportTaskDto>> GetTasksAsync([FromQuery] PagedRequest query)
    {
        RefAsync<int> total = 0;

        var items = await _exportTaskRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.RequestUserId == CurrentUser.UserId && x.IsDeleted == false)
            .OrderByDescending(x => x.CreatedTime)
            .Select(x => new ExportTaskDto
            {
                Id = x.Id,
                BusinessType = x.BusinessType,
                Status = x.Status,
                FileName = x.FileName,
                FileUrl = x.FileUrl,
                RowCount = x.RowCount,
                FinishedTime = x.FinishedTime,
                ErrorMessage = x.ErrorMessage,
                CreatedTime = x.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<ExportTaskDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/export/tasks/{id:long}")]
    [HttpGet]
    public async Task<ExportTaskDto> GetTaskAsync(long id)
    {
        var entity = await _exportTaskRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("导出任务不存在");

        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && entity.RequestUserId != CurrentUser.UserId)
        {
            throw BusinessException.Forbidden("无权查看他人的导出任务");
        }

        return new ExportTaskDto
        {
            Id = entity.Id,
            BusinessType = entity.BusinessType,
            Status = entity.Status,
            FileName = entity.FileName,
            FileUrl = entity.FileUrl,
            RowCount = entity.RowCount,
            FinishedTime = entity.FinishedTime,
            ErrorMessage = entity.ErrorMessage,
            CreatedTime = entity.CreatedTime
        };
    }

    private static string HomeworkStatusText(int status) => status switch
    {
        (int)HomeworkStudentStatus.Pending => "待提交",
        (int)HomeworkStudentStatus.Submitted => "已提交",
        (int)HomeworkStudentStatus.Reviewed => "已批改",
        _ => "未知"
    };

    private async Task<(string FileName, string Csv, int RowCount)> BuildCsvAsync(long tenantId, ExportRequestInput input, long? scopedTeacherId)
    {
        var from = input.From ?? DateTime.UtcNow.AddMonths(-1);
        var to = input.To ?? DateTime.UtcNow;

        var suffix = DateTime.UtcNow.AddHours(8).ToString("yyyyMMddHHmmss");

        if (input.BusinessType == "HOMEWORK")
        {
            var rows = await _homeworkStudentRepo.AsQueryable()
                .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
                .InnerJoin<Student>((hs, h, s) => hs.StudentId == s.Id)
                .LeftJoin<Submission>((hs, h, s, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
                .Where((hs, h, s, sub) => hs.TenantId == tenantId && hs.IsDeleted == false && h.IsDeleted == false)
                .WhereIF(scopedTeacherId.HasValue, (hs, h, s, sub) => h.TeacherId == scopedTeacherId!.Value)
                .WhereIF(input.CourseId.HasValue, (hs, h, s, sub) => h.CourseId == input.CourseId!.Value)
                .WhereIF(input.StudentId.HasValue, (hs, h, s, sub) => hs.StudentId == input.StudentId!.Value)
                .Where((hs, h, s, sub) => h.CreatedTime >= from && h.CreatedTime < to)
                .OrderByDescending((hs, h, s, sub) => h.CreatedTime)
                .Select((hs, h, s, sub) => new
                {
                    h.Title,
                    CourseId = h.CourseId,
                    StudentName = s.RealName,
                    hs.Status,
                    sub.SubmitTime,
                    sub.Score,
                    sub.IsLate
                })
                .ToListAsync();

            var sb = new global::System.Text.StringBuilder();
            sb.AppendLine("作业,学生,状态,提交时间,得分,是否逾期");
            foreach (var row in rows)
            {
                var submitText = row.SubmitTime != default ? row.SubmitTime.AddHours(8).ToString("yyyy-MM-dd HH:mm") : string.Empty;
                var lateText = row.IsLate == true ? "是" : "否";
                sb.AppendLine($"{Escape(row.Title)},{Escape(row.StudentName)},{HomeworkStatusText(row.Status)},{submitText},{row.Score},{lateText}");
            }

            return ($"作业导出_{suffix}.csv", sb.ToString(), rows.Count);
        }

        // 默认：签到导出（doc 6 导出字段）
        var attendance = await _attendanceRepo.AsQueryable()
            .InnerJoin<Schedule>((a, s) => a.ScheduleId == s.Id)
            .InnerJoin<Course>((a, s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((a, s, c, t) => s.TeacherId == t.Id)
            .InnerJoin<Student>((a, s, c, t, stu) => a.StudentId == stu.Id)
            .Where((a, s, c, t, stu) => a.TenantId == tenantId && a.IsDeleted == false && s.IsDeleted == false)
            .Where((a, s, c, t, stu) => s.StartTime >= from && s.StartTime < to)
            .WhereIF(scopedTeacherId.HasValue, (a, s, c, t, stu) => s.TeacherId == scopedTeacherId!.Value)
            .WhereIF(input.StudentId.HasValue, (a, s, c, t, stu) => a.StudentId == input.StudentId!.Value)
            .WhereIF(input.CourseId.HasValue, (a, s, c, t, stu) => s.CourseId == input.CourseId!.Value)
            .OrderBy((a, s, c, t, stu) => s.StartTime)
            .Select((a, s, c, t, stu) => new
            {
                c.CourseName,
                TeacherName = t.RealName,
                s.StartTime,
                s.EndTime,
                StudentName = stu.RealName,
                a.Status,
                a.SignInTime,
                a.SignInType
            })
            .ToListAsync();

        var builder = new global::System.Text.StringBuilder();
        builder.AppendLine("课程,教师,开始时间,结束时间,学生,状态,签到时间,签到方式");

        foreach (var row in attendance)
        {
            builder.AppendLine(string.Join(',',
                Escape(row.CourseName),
                Escape(row.TeacherName),
                row.StartTime.AddHours(8).ToString("yyyy-MM-dd HH:mm"),
                row.EndTime.AddHours(8).ToString("HH:mm"),
                Escape(row.StudentName),
                EnumDisplay.AttendanceText(row.Status),
                row.SignInTime?.AddHours(8).ToString("yyyy-MM-dd HH:mm") ?? string.Empty,
                EnumDisplay.SignInTypeText(row.SignInType)));
        }

        return ($"签到导出_{suffix}.csv", builder.ToString(), attendance.Count);
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var safe = value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? "'" + value
            : value;

        return safe.Contains(',') || safe.Contains('"') || safe.Contains('\n') || safe.Contains('\r')
            ? $"\"{safe.Replace("\"", "\"\"")}\""
            : safe;
    }
}
