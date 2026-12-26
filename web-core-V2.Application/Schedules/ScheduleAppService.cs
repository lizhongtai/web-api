using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Schedules.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Infrastructure.WeChat;
using System.Text.Json;

namespace web_core_V2.Application.Schedules;

/// <summary>排课与周期规则服务（doc 23 / doc 24 / doc 11）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class ScheduleAppService : IScheduleAppService, IDynamicApiController, IScoped
{
    private readonly IDistributedLockService _lock;
    private readonly IRedisService _redis;
    private readonly IMessageWriter _messageWriter;
    private readonly ILogger<ScheduleAppService> _logger;
    private readonly ScheduleGenerationService _scheduleGenerationService;
    private readonly ParentUserLookup _parentLookup;
    private readonly IStorageService _storage;

    private readonly ISqlSugarClient _sqlSugarClient;
    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<Course> _courseRepo;
    private readonly IRepository<CourseStudent> _courseStudentRepo;
    private readonly IRepository<CourseTransaction> _courseTransactionRepo;
    private readonly IRepository<LeaveRequest> _leaveRequestRepo;
    private readonly IRepository<MakeupRecord> _makeupRecordRepo;
    private readonly IRepository<NotificationTask> _notificationTaskRepo;
    private readonly IRepository<ParentConfirmation> _parentConfirmationRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ScheduleChangeLog> _scheduleChangeLogRepo;
    private readonly IRepository<ScheduleRule> _scheduleRuleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<StudentCourseAccount> _studentCourseAccountRepo;
    private readonly IRepository<Teacher> _teacherRepo;

    private readonly IDataScopeService _dataScope;

    public ScheduleAppService(
        IDataScopeService dataScope,
        ISqlSugarClient sqlSugarClient,
        IDistributedLockService lockService,
        IRedisService redis,
        IMessageWriter messageWriter,
        ScheduleGenerationService scheduleGenerationService,
        ParentUserLookup parentLookup,
        IStorageService storage,
        ILogger<ScheduleAppService> logger,
        IRepository<Attendance> attendanceRepo,
        IRepository<Course> courseRepo,
        IRepository<CourseStudent> courseStudentRepo,
        IRepository<CourseTransaction> courseTransactionRepo,
        IRepository<LeaveRequest> leaveRequestRepo,
        IRepository<MakeupRecord> makeupRecordRepo,
        IRepository<NotificationTask> notificationTaskRepo,
        IRepository<ParentConfirmation> parentConfirmationRepo,
        IRepository<ParentStudent> parentStudentRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<ScheduleChangeLog> scheduleChangeLogRepo,
        IRepository<ScheduleRule> scheduleRuleRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Student> studentRepo,
        IRepository<StudentCourseAccount> studentCourseAccountRepo,
        IRepository<Teacher> teacherRepo)
    {
        _dataScope = dataScope;
        _sqlSugarClient = sqlSugarClient;
        _attendanceRepo = attendanceRepo;
        _courseRepo = courseRepo;
        _courseStudentRepo = courseStudentRepo;
        _courseTransactionRepo = courseTransactionRepo;
        _leaveRequestRepo = leaveRequestRepo;
        _makeupRecordRepo = makeupRecordRepo;
        _notificationTaskRepo = notificationTaskRepo;
        _parentConfirmationRepo = parentConfirmationRepo;
        _parentStudentRepo = parentStudentRepo;
        _scheduleRepo = scheduleRepo;
        _scheduleChangeLogRepo = scheduleChangeLogRepo;
        _scheduleRuleRepo = scheduleRuleRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _studentRepo = studentRepo;
        _studentCourseAccountRepo = studentCourseAccountRepo;
        _teacherRepo = teacherRepo;

        _lock = lockService;
        _redis = redis;
        _messageWriter = messageWriter;
        _scheduleGenerationService = scheduleGenerationService;
        _parentLookup = parentLookup;
        _storage = storage;
        _logger = logger;
    }


    /// <summary>创建排课（doc 20 + doc 10 三层防护）</summary>
    [Route("/api/schedules")]
    [HttpPost]
    [OperationLog("Schedule", "Create")]
    public async Task<CreateScheduleResultDto> CreateAsync([FromBody] CreateScheduleInput input)
    {
        ValidateTimeRange(input.StartTime, input.EndTime);
        await EnsureCourseAccessibleAsync(input.CourseId);

        var teacherId = await ResolveTeacherIdAsync(input);
        var start = input.StartTime.ToUtc();
        var end = input.EndTime.ToUtc();

        if (!string.IsNullOrWhiteSpace(input.IdempotencyKey))
        {
            var cachedId = await _redis.GetAsync($"idempotent:schedule:{CurrentUser.TenantId}:{input.IdempotencyKey}");
            if (!string.IsNullOrEmpty(cachedId) && long.TryParse(cachedId, out var existingId))
            {
                var existed = await _scheduleRepo.AsQueryable()
                    .Where(x => x.Id == existingId && x.TenantId == CurrentUser.TenantId)
                    .FirstAsync();

                if (existed is not null)
                {
                    return new CreateScheduleResultDto
                    {
                        ScheduleId = existed.Id,
                        ScheduleNo = existed.ScheduleNo,
                        IdempotentHit = true
                    };
                }
            }
        }

        var lockKey = BuildLockKey(teacherId, start);
        await using var handle = await _lock.LockAsync(lockKey, TimeSpan.FromSeconds(10));
        if (!handle.Acquired)
        {
            throw new BusinessException(ErrorCode.ScheduleConflict, "排课操作过于频繁，请稍后重试");
        }

        var conflictStudentIds = input.StudentIds is { Count: > 0 }
            ? input.StudentIds
            : await _courseStudentRepo.AsQueryable()
                .Where(x => x.CourseId == input.CourseId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.StudentId)
                .ToListAsync();
        await EnsureNoConflictAsync(teacherId, start, end, null, conflictStudentIds);

        var schedule = new Schedule
        {
            TeacherId = teacherId,
            CourseId = input.CourseId,
            StartTime = start,
            EndTime = end,
            Location = input.Location,
            Status = (int)ScheduleStatus.Scheduled,
            SourceType = (int)ScheduleSourceType.Manual,
            ScheduleNo = GenerateScheduleNo(),
            Remark = input.Remark
        };
        CurrentUser.FillCreate(schedule, CurrentUser.TenantId, CurrentUser.UserId);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            schedule.Id = await _scheduleRepo.Insertable(schedule).ExecuteReturnBigIdentityAsync();

            await SyncStudentsAsync(schedule, input.StudentIds, allowClear: true);
            await WriteChangeLogAsync(schedule, ScheduleChangeType.Create, null, null, input.Remark);
            await ScheduleRemindersAsync(schedule);
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        if (!string.IsNullOrWhiteSpace(input.IdempotencyKey))
        {
            await _redis.SetAsync(
                $"idempotent:schedule:{CurrentUser.TenantId}:{input.IdempotencyKey}",
                schedule.Id.ToString(),
                TimeSpan.FromHours(12));
        }

        var courseName = await GetCourseNameAsync(schedule.CourseId);
        var timeRange = $"{ToChinaTime(schedule.StartTime):MM-dd HH:mm}~{ToChinaTime(schedule.EndTime):HH:mm}";
        var locSuffix = string.IsNullOrWhiteSpace(schedule.Location) ? "" : $"（地点：{schedule.Location}）";
        await NotifyParentsOfScheduleAsync(
            schedule,
            "新排课通知",
            $"「{courseName}」已安排新课次：{timeRange}{locSuffix}，请合理安排时间按时上课");

        return new CreateScheduleResultDto { ScheduleId = schedule.Id, ScheduleNo = schedule.ScheduleNo };
    }

    /// <summary>修改排课：修改自身不参与冲突判断（doc 46）</summary>
    [Route("/api/schedules/{id:long}")]
    [HttpPut]
    [OperationLog("Schedule", "Update")]
    public async Task<long> UpdateScheduleAsync(long id, [FromBody] UpdateScheduleInput input)
    {
        ValidateTimeRange(input.StartTime, input.EndTime);

        var schedule = await GetOwnedAsync(id, editable: true);
        var start = input.StartTime.ToUtc();
        var end = input.EndTime.ToUtc();

        var lockKey = BuildLockKey(schedule.TeacherId, start);
        await using var handle = await _lock.LockAsync(lockKey, TimeSpan.FromSeconds(10));
        if (!handle.Acquired)
        {
            throw new BusinessException(ErrorCode.ScheduleConflict, "排课操作过于频繁，请稍后重试");
        }

        var updateStudentIds = input.StudentIds is not null
            ? input.StudentIds.Where(x => x > 0).Distinct().ToList()
            : await _scheduleStudentRepo.AsQueryable()
                .Where(x => x.ScheduleId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status != (int)ScheduleStudentStatus.Removed)
                .Select(x => x.StudentId)
                .ToListAsync();
        await EnsureNoConflictAsync(schedule.TeacherId, start, end, id, updateStudentIds);

        var oldStart = schedule.StartTime;
        var oldEnd = schedule.EndTime;
        var oldLocation = schedule.Location;

        schedule.StartTime = start;
        schedule.EndTime = end;
        schedule.Location = input.Location;
        schedule.Remark = input.Remark;
        CurrentUser.FillUpdate(schedule, CurrentUser.UserId);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            await _scheduleRepo.Updateable(schedule)
                .UpdateColumns(x => new
                {
                    x.StartTime, x.EndTime, x.Location, x.Remark, x.UpdatedTime, x.UpdatedUserId
                })
                .ExecuteCommandAsync();

            await SyncStudentsAsync(schedule, input.StudentIds, allowClear: true);
            await WriteChangeLogAsync(schedule, ScheduleChangeType.Update, (oldStart, oldEnd, oldLocation), (start, end, input.Location), null);
            await RebuildRemindersAsync(schedule);
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        await NotifyStudentsAsync(
            schedule,
            MessageType.ScheduleChange,
            "课程时间已调整",
            $"您的课程已调整到 {ToChinaTime(start):yyyy-MM-dd HH:mm}~{ToChinaTime(end):HH:mm}",
            templateCode: AppConstants.TemplateCode.ScheduleChanged);
            return id;
    }

    /// <summary>取消排课</summary>
    [Route("/api/schedules/{id:long}/cancel")]
    [HttpPost]
    [OperationLog("Schedule", "Cancel")]
    public async Task<bool> CancelScheduleAsync(long id, [FromBody] CancelInput input)
    {
        await CancelAsync(id, input.Reason);
        return true;
    }

    [NonAction]
    public async Task CancelAsync(long id, string reason)
    {
        var schedule = await GetOwnedAsync(id, editable: true);

        // 进行中的课不允许取消（与 Web / 小程序端按钮显隐保持一致）
        if (schedule.Status == (int)ScheduleStatus.InProgress)
        {
            throw BusinessException.StatusInvalid("课程正在进行中，不能取消排课");
        }

        var oldStatus = schedule.Status;
        schedule.Status = (int)ScheduleStatus.Cancelled;
        CurrentUser.FillUpdate(schedule, CurrentUser.UserId);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            await _scheduleRepo.Updateable(schedule)
                .UpdateColumns(x => new { x.Status, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();

            await WriteChangeLogAsync(schedule, ScheduleChangeType.Cancel, null, null, reason);
            await CancelRemindersAsync(schedule);
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        await NotifyStudentsAsync(
            schedule,
            MessageType.ScheduleChange,
            "课程已取消",
            $"{ToChinaTime(schedule.StartTime):yyyy-MM-dd HH:mm} 的课程已取消：{reason}",
            AppConstants.TemplateCode.ScheduleChanged);
    }

    /// <summary>调课：不覆盖原课程，新增一条 SourceType=Rescheduled 的实例（doc 12）
    /// 业务限制：每门课程（课次链）仅允许挪动一次，再次挪动直接拒绝。</summary>
    [Route("/api/schedules/{id:long}/reschedule")]
    [HttpPost]
    [OperationLog("Schedule", "Reschedule")]
    public async Task<CreateScheduleResultDto> RescheduleAsync(long id, [FromBody] RescheduleInput input)
    {
        ValidateTimeRange(input.NewStartTime, input.NewEndTime);

        var schedule = await GetOwnedAsync(id, editable: true);

        // 进行中的课不允许挪动（与 Web / 小程序端按钮显隐保持一致）
        if (schedule.Status == (int)ScheduleStatus.InProgress)
        {
            throw BusinessException.StatusInvalid("课程正在进行中，不能挪课");
        }

        // 每门课程仅允许挪动一次：挪课产物（SourceType=Rescheduled）不允许再次挪动
        if (schedule.SourceType == (int)ScheduleSourceType.Rescheduled)
        {
            throw new BusinessException(ErrorCode.ScheduleStatusInvalid, "该课程已挪课一次，不允许再次挪动");
        }

        var start = input.NewStartTime.ToUtc();
        var end = input.NewEndTime.ToUtc();

        var lockKey = BuildLockKey(schedule.TeacherId, start);
        await using var handle = await _lock.LockAsync(lockKey, TimeSpan.FromSeconds(10));
        if (!handle.Acquired)
        {
            throw new BusinessException(ErrorCode.ScheduleConflict, "排课操作过于频繁，请稍后重试");
        }

        var studentIds = await _scheduleStudentRepo.AsQueryable()
            .Where(x => x.ScheduleId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status != (int)ScheduleStudentStatus.Removed)
            .Select(x => x.StudentId)
            .ToListAsync();

        await EnsureNoConflictAsync(schedule.TeacherId, start, end, id, studentIds);

        var oldStart = schedule.StartTime;
        var oldEnd = schedule.EndTime;
        var oldLocation = schedule.Location;

        var oldSchedule = schedule;
        oldSchedule.Status = (int)ScheduleStatus.Rescheduled;
        CurrentUser.FillUpdate(oldSchedule, CurrentUser.UserId);

        var newSchedule = new Schedule
        {
            TeacherId = oldSchedule.TeacherId,
            CourseId = oldSchedule.CourseId,
            RuleId = oldSchedule.RuleId,
            ScheduleNo = GenerateScheduleNo(),
            StartTime = start,
            EndTime = end,
            Location = input.Location ?? oldSchedule.Location,
            Status = (int)ScheduleStatus.Scheduled,
            SourceType = (int)ScheduleSourceType.Rescheduled,
            ParentScheduleId = oldSchedule.Id,
            Remark = oldSchedule.Remark
        };
        CurrentUser.FillCreate(newSchedule, CurrentUser.TenantId, CurrentUser.UserId);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            await _scheduleRepo.Updateable(oldSchedule)
                .UpdateColumns(x => new { x.Status, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();

            newSchedule.Id = await _scheduleRepo.Insertable(newSchedule).ExecuteReturnBigIdentityAsync();

            await SyncStudentsAsync(newSchedule, studentIds);
            await WriteChangeLogAsync(
                newSchedule,
                ScheduleChangeType.Reschedule,
                (oldStart, oldEnd, oldLocation),
                (start, end, input.Location ?? oldLocation),
                input.Reason);
            await CancelRemindersAsync(oldSchedule);
            await ScheduleRemindersAsync(newSchedule);
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        await NotifyStudentsAsync(
            newSchedule,
            MessageType.ScheduleChange,
            "课程已调课",
            $"原 {ToChinaTime(oldStart):yyyy-MM-dd HH:mm} 的课程调整到 {ToChinaTime(start):yyyy-MM-dd HH:mm}~{ToChinaTime(end):HH:mm}",
            AppConstants.TemplateCode.ScheduleChanged);

        return new CreateScheduleResultDto { ScheduleId = newSchedule.Id, ScheduleNo = newSchedule.ScheduleNo };
    }



    /// <summary>
    /// 依据周期规则生成未来 N 天课程实例，由 GenerateScheduleJob 每日 02:00 触发（doc 32）
    /// </summary>
    [Route("/api/schedules/generate")]
    [HttpPost]
    [OperationLog("Schedule", "Generate")]
    public Task<int> GenerateFromRulesAsync([FromQuery] int days = 60)
        => _scheduleGenerationService.GenerateAsync(CurrentUser.TenantId, days, CurrentUser.UserId);



    private static void ValidateTimeRange(DateTime start, DateTime end)
    {
        if (start == default)
        {
            throw BusinessException.Param("请选择开始时间");
        }

        if (end <= start)
        {
            throw BusinessException.Param("结束时间必须晚于开始时间");
        }
    }

    private async Task<long> ResolveTeacherIdAsync(CreateScheduleInput input)
    {
        // 管理员显式指定老师：以指定为准
        if (input.TeacherId.HasValue && (CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin)))
        {
            return input.TeacherId.Value;
        }

        // 管理员未指定：用「课程归属老师」兜底——排课必然挂在某门课上，
        // 课程本身带 TeacherId，让前端去猜老师既不可靠也没必要。
        if (CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            var courseTeacherId = await _courseRepo.AsQueryable()
                .Where(x => x.Id == input.CourseId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.TeacherId)
                .FirstAsync();

            if (courseTeacherId > 0)
            {
                return courseTeacherId;
            }
        }

        return CurrentUser.RequireTeacherId();
    }

    private static string BuildLockKey(long teacherId, DateTime start)
        => $"schedule:{teacherId}:{start:yyyyMMdd}";

    /// <summary>冲突检测（doc 9）</summary>
    private async Task<Tuple<bool, long?>> HasConflictAsync(
        long teacherId,
        DateTime start,
        DateTime end,
        long? excludeScheduleId)
    {
        var conflict = await _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId)
            .Where(x => x.TeacherId == teacherId)
            .Where(x => ScheduleConflictStatuses.Value.Contains(x.Status))
            .Where(x => x.IsDeleted == false)
            .Where(x => x.StartTime < end && x.EndTime > start)
            .WhereIF(excludeScheduleId.HasValue, x => x.Id != excludeScheduleId!.Value)
            .Select(x => x.Id)
            .FirstAsync();

        return Tuple.Create(conflict != 0, conflict != 0 ? conflict : (long?)null);
    }

    private static DateTime ToChinaTime(DateTime dt)
        => (dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc)).AddHours(8);

    private async Task EnsureNoConflictAsync(long teacherId, DateTime start, DateTime end, long? excludeScheduleId, List<long>? studentIds = null)
    {
        var conflict = await _scheduleRepo.AsQueryable()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
            .Where((s, c) => s.TenantId == CurrentUser.TenantId && s.TeacherId == teacherId &&
                              ScheduleConflictStatuses.Value.Contains(s.Status) && s.IsDeleted == false &&
                              s.StartTime < end && s.EndTime > start)
            .WhereIF(excludeScheduleId.HasValue, (s, c) => s.Id != excludeScheduleId!.Value)
            .Select((s, c) => new { s.Id, s.StartTime, s.EndTime, c.CourseName })
            .FirstAsync();

        if (conflict != null)
        {
            throw BusinessException.Conflict(
                conflict.Id,
                $"教师与「{conflict.CourseName}」{ToChinaTime(conflict.StartTime):MM-dd HH:mm}~{ToChinaTime(conflict.EndTime):HH:mm} 时间冲突");
        }

        if (studentIds is { Count: > 0 })
        {
            var distinctStudentIds = studentIds.Distinct().ToList();
            var studentConflict = await _scheduleStudentRepo.AsQueryable()
                .InnerJoin<Schedule>((ss, s) => ss.ScheduleId == s.Id)
                .InnerJoin<Course>((ss, s, c) => s.CourseId == c.Id)
                .InnerJoin<Student>((ss, s, c, st) => ss.StudentId == st.Id)
                .Where((ss, s, c, st) => ss.TenantId == CurrentUser.TenantId && ss.IsDeleted == false &&
                                         ss.Status != (int)ScheduleStudentStatus.Removed &&
                                         distinctStudentIds.Contains(ss.StudentId) &&
                                         s.TenantId == CurrentUser.TenantId && s.IsDeleted == false &&
                                         ScheduleConflictStatuses.Value.Contains(s.Status) &&
                                         s.StartTime < end && s.EndTime > start)
                .WhereIF(excludeScheduleId.HasValue, (ss, s, c, st) => s.Id != excludeScheduleId!.Value)
                .Select((ss, s, c, st) => new { s.Id, s.StartTime, s.EndTime, c.CourseName, StudentName = st.RealName })
                .FirstAsync();

            if (studentConflict != null)
            {
                throw BusinessException.Conflict(
                    studentConflict.Id,
                    $"学生「{studentConflict.StudentName}」与「{studentConflict.CourseName}」{ToChinaTime(studentConflict.StartTime):MM-dd HH:mm}~{ToChinaTime(studentConflict.EndTime):HH:mm} 时间冲突");
            }
        }
    }

    /// <summary>资源归属 + 状态校验（doc 38）</summary>
    [NonAction]
    public async Task<Schedule> GetOwnedAsync(long id, bool editable = false)
    {
        var entity = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("排课不存在");

        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
            {
                if (CurrentUser.GetTeacherId() != entity.TeacherId)
                {
                    throw BusinessException.Forbidden("无权访问该课程");
                }
            }
            else
            {
                if (editable)
                {
                    throw BusinessException.Forbidden("仅老师或管理员可操作该课程");
                }

                if (CurrentUser.IsInRole(AppConstants.Role.Student))
                {
                    var studentId = await _dataScope.RequireStudentIdAsync();
                    var enrolled = await _scheduleStudentRepo.AsQueryable()
                        .AnyAsync(x => x.ScheduleId == id && x.StudentId == studentId &&
                                       x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
                    if (!enrolled)
                    {
                        throw BusinessException.Forbidden("无权访问该课程");
                    }
                }
                else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
                {
                    var childIds = await _dataScope.GetMyChildIdsAsync();
                    var enrolled = childIds.Count > 0 && await _scheduleStudentRepo.AsQueryable()
                        .AnyAsync(x => x.ScheduleId == id && childIds.Contains(x.StudentId) &&
                                       x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
                    if (!enrolled)
                    {
                        throw BusinessException.Forbidden("无权访问该课程");
                    }
                }
                else
                {
                    throw BusinessException.Forbidden("无权访问该课程");
                }
            }
        }

        if (editable && entity.Status is not ((int)ScheduleStatus.Scheduled) and not ((int)ScheduleStatus.InProgress))
        {
            throw BusinessException.StatusInvalid();
        }

        return entity;
    }

    private async Task SyncStudentsAsync(Schedule schedule, List<long>? studentIds, bool allowClear = false)
    {
        if (studentIds is null || (!allowClear && studentIds.Count == 0))
        {
            return;
        }

        var targetIds = studentIds.Where(x => x > 0).Distinct().ToList();

        // 必须带 IsDeleted == false 过滤，否则被移除（软删）过的学生永远无法再次加回该课次
        var exists = await _scheduleStudentRepo.AsQueryable()
            .Where(x => x.ScheduleId == schedule.Id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.StudentId)
            .ToListAsync();

        var toAdd = targetIds.Except(exists).ToList();
        if (toAdd.Count > 0)
        {
            var rows = toAdd.Select(studentId =>
            {
                var row = new ScheduleStudent
                {
                    ScheduleId = schedule.Id,
                    StudentId = studentId,
                    Status = (int)ScheduleStudentStatus.Normal
                };
                CurrentUser.FillCreate(row, CurrentUser.TenantId, CurrentUser.UserId);
                return row;
            }).ToArray();

            await _scheduleStudentRepo.Insertable(rows).ExecuteCommandAsync();
        }

        var toRemove = exists.Except(targetIds).ToList();
        foreach (var studentId in toRemove)
        {
            await _scheduleStudentRepo.Updateable()
                .SetColumns(x => x.Status == (int)ScheduleStudentStatus.Removed)
                .SetColumns(x => x.IsDeleted == true)
                .Where(x => x.ScheduleId == schedule.Id && x.StudentId == studentId &&
                            x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ExecuteCommandAsync();
        }
    }

    private async Task SyncStudentsByCourseAsync(Schedule schedule, long courseId)
    {
        var studentIds = await _courseStudentRepo.AsQueryable()
            .Where(x => x.CourseId == courseId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                        x.Status == (int)CommonStatus.Enabled)
            .Select(x => x.StudentId)
            .ToListAsync();

        await SyncStudentsAsync(schedule, studentIds);
    }

    private async Task WriteChangeLogAsync(
        Schedule schedule,
        ScheduleChangeType changeType,
        (DateTime Start, DateTime End, string? Location)? oldValue,
        (DateTime Start, DateTime End, string? Location)? newValue,
        string? reason)
    {
        var log = new ScheduleChangeLog
        {
            ScheduleId = schedule.Id,
            TenantId = CurrentUser.TenantId,
            ChangeType = (int)changeType,
            OldStartTime = oldValue?.Start,
            OldEndTime = oldValue?.End,
            OldLocation = oldValue?.Location,
            NewStartTime = newValue?.Start ?? schedule.StartTime,
            NewEndTime = newValue?.End ?? schedule.EndTime,
            NewLocation = newValue?.Location ?? schedule.Location,
            Reason = reason,
            OperatorId = CurrentUser.UserId,
            CreatedTime = DateTime.UtcNow
        };

        await _scheduleChangeLogRepo.Insertable(log).ExecuteCommandAsync();
    }

    private async Task ScheduleRemindersAsync(Schedule schedule)
    {
        var userIds = await GetScheduleParticipantUserIdsAsync(schedule, onlyStudents: false, includeParents: true);
        var tasks = NotificationTaskHelper.BuildScheduleTasks(schedule, userIds, DateTime.UtcNow);
        if (tasks.Count > 0)
        {
            await _notificationTaskRepo.Insertable(tasks).ExecuteCommandAsync();
        }
    }

    private async Task RebuildRemindersAsync(Schedule schedule)
    {
        await CancelRemindersAsync(schedule);
        await ScheduleRemindersAsync(schedule);
    }

    private async Task CancelRemindersAsync(Schedule schedule)
    {
        var now = DateTime.UtcNow;
        await _notificationTaskRepo.Updateable()
            .SetColumns(x => x.Status == (int)NotificationStatus.Cancelled)
            .SetColumns(x => x.UpdatedTime == now)
            .Where(x => x.ScheduleId == schedule.Id && x.TenantId == CurrentUser.TenantId &&
                        x.Status == (int)NotificationStatus.Pending)
            .ExecuteCommandAsync();
    }

    private async Task<List<long>> GetScheduleParticipantUserIdsAsync(
        Schedule schedule,
        bool onlyStudents,
        bool includeParents = false)
    {
        var studentRows = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Student>((ss, s) => ss.StudentId == s.Id)
            .Where((ss, s) => ss.ScheduleId == schedule.Id && ss.TenantId == CurrentUser.TenantId && ss.IsDeleted == false)
            .Select((ss, s) => new { ss.StudentId, s.UserId })
            .ToListAsync();

        var result = studentRows
            .Where(x => x.UserId.HasValue && x.UserId.Value > 0)
            .Select(x => x.UserId!.Value)
            .ToList();

        if (!onlyStudents)
        {
            var teacherUserId = await _teacherRepo.AsQueryable()
                .Where(x => x.Id == schedule.TeacherId && x.TenantId == CurrentUser.TenantId)
                .Select(x => x.UserId)
                .FirstAsync();

            if (teacherUserId != 0)
            {
                result.Add(teacherUserId);
            }
        }

        if (includeParents)
        {
            var studentIds = studentRows.Select(x => x.StudentId).Where(x => x > 0).Distinct().ToList();
            if (studentIds.Count > 0)
            {
                var parentUserIds = await _parentStudentRepo.AsQueryable()
                    .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
                    .Where((ps, p) =>
                        studentIds.Contains(ps.StudentId) &&
                        ps.TenantId == CurrentUser.TenantId &&
                        ps.IsDeleted == false &&
                        ps.Status == (int)CommonStatus.Enabled &&
                        p.TenantId == CurrentUser.TenantId &&
                        p.IsDeleted == false &&
                        p.UserId > 0)
                    .Select((ps, p) => p.UserId)
                    .Distinct()
                    .ToListAsync();

                result.AddRange(parentUserIds);
            }
        }

        return result.Distinct().ToList();
    }

    private async Task NotifyStudentsAsync(
        Schedule schedule,
        MessageType messageType,
        string title,
        string content,
        string? templateCode = null)
    {
        // 课程变更通知同步覆盖：学生 + 授课老师 + 绑定家长
        var userIds = await GetScheduleParticipantUserIdsAsync(schedule, onlyStudents: false, includeParents: true);
        try
        {
            await _messageWriter.SendToManyAsync(
                CurrentUser.TenantId,
                userIds,
                messageType,
                title,
                content,
                RelatedType.Schedule,
                schedule.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "发送站内信失败 {ScheduleId}", schedule.Id);
        }

        if (!string.IsNullOrWhiteSpace(templateCode) && userIds.Count > 0)
        {
            var courseName = await _courseRepo.AsQueryable()
                .Where(x => x.Id == schedule.CourseId && x.TenantId == CurrentUser.TenantId)
                .Select(x => x.CourseName)
                .FirstAsync();

            var wxData = new Dictionary<string, object>
            {
                ["thing12"] = WeChatTemplateValue.Thing(courseName, "课程通知"),
                ["thing3"] = WeChatTemplateValue.Thing(schedule.Location, "待定教室"),
                ["time19"] = WeChatTemplateValue.Time(ToChinaTime(schedule.StartTime)),
                ["time20"] = WeChatTemplateValue.Time(ToChinaTime(schedule.EndTime)),
                ["thing4"] = WeChatTemplateValue.Thing(title, "课程变更")
            };

            await _messageWriter.SendWeChatSubscribeAsync(
                CurrentUser.TenantId,
                userIds,
                templateCode,
                wxData,
                page: $"pages/lesson-detail/lesson-detail?id={schedule.Id}");
        }
    }

    private async Task EnsureAttendanceRowAsync(long scheduleId, long studentId)
    {
        var exists = await _attendanceRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == scheduleId && x.StudentId == studentId && x.TenantId == CurrentUser.TenantId);

        if (exists)
        {
            return;
        }

        var attendance = new Attendance
        {
            ScheduleId = scheduleId,
            StudentId = studentId,
            Status = (int)AttendanceStatus.NotSigned,
            SignInType = (int)SignInType.Manual
        };
        CurrentUser.FillCreate(attendance, CurrentUser.TenantId, CurrentUser.UserId);

        await _attendanceRepo.Insertable(attendance).ExecuteCommandAsync();
    }

    private static string GenerateScheduleNo() => $"SCH{DateTime.UtcNow:yyyyMMddHHmmssfff}{Guid.NewGuid():N}"[..24];

    private static List<int> ParseWeekdays(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<int>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    [Route("/api/schedules")]
    [HttpGet]
    public async Task<PagedResult<ScheduleListDto>> GetPagedAsync([FromQuery] ScheduleQueryInput query)
    {
        RefAsync<int> total = 0;

        var stmt = await BuildScheduleQueryAsync(query);

        var items = await stmt
            // 展示口径：已取消(4) 与 已挪课(5) 的课次都不再出现。
            // 「已挪课」是挪课设计的历史痕迹——原课次置 5、另起一条 SourceType=Rescheduled 的产物（doc 12）。
            // 原课次仍然留在库里以保留审计链，但任何面向用户的排课列表/日历都必须排除它，
            // 否则同一天同一门课会同时展示「原课次 + 挪课产物」，看上去就是两条重复/冲突的课表。
            // 此处是唯一权威口径：不要把这条规则下放给各端前端各自实现（W 端曾因此在 4 处重复过滤，
            // 而小程序端漏了，直接导致课表重复）。
            .WhereIF(!query.Status.HasValue || (query.Status.Value != (int)ScheduleStatus.Cancelled && query.Status.Value != (int)ScheduleStatus.Rescheduled),
                (s, c, t) => s.Status != (int)ScheduleStatus.Cancelled && s.Status != (int)ScheduleStatus.Rescheduled)
            .OrderByIF(!query.Desc, (s, c, t) => s.StartTime, OrderByType.Asc)
            .OrderByIF(query.Desc, (s, c, t) => s.StartTime, OrderByType.Desc)
            .Select((s, c, t) => new ScheduleListDto
            {
                Id = s.Id,
                ScheduleNo = s.ScheduleNo,
                CourseId = s.CourseId,
                CourseName = c.CourseName,
                TeacherId = s.TeacherId,
                TeacherName = t.RealName,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                Location = s.Location,
                Status = s.Status,
                SourceType = s.SourceType,
                ParentScheduleId = s.ParentScheduleId,
                Remark = s.Remark
            })
            .ToPageListAsync(query.Page, query.Take, total);

        await FillStudentsAsync(items);

        if (items.Count > 0)
        {
            var scheduleIds = items.Select(x => x.Id).Distinct().ToList();
            var hwRows = await _sqlSugarClient.Queryable<Homework>()
                .Where(h => h.ScheduleId.HasValue && scheduleIds.Contains(h.ScheduleId.Value) &&
                            h.TenantId == CurrentUser.TenantId && h.IsDeleted == false)
                .OrderByDescending(h => h.CreatedTime)
                .OrderByDescending(h => h.Id)
                .Select(h => new { ScheduleId = h.ScheduleId!.Value, h.Id })
                .ToListAsync();

            var hwMap = hwRows
                .GroupBy(x => x.ScheduleId)
                .ToDictionary(g => g.Key, g => g.First().Id);

            foreach (var item in items)
            {
                if (hwMap.TryGetValue(item.Id, out var hwId))
                {
                    item.HomeworkId = hwId;
                }
            }
        }

        return new PagedResult<ScheduleListDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/schedules/{id:long}")]
    [HttpGet]
    public async Task<ScheduleDetailDto> GetDetailAsync(long id)
    {
        var schedule = await GetOwnedAsync(id);
        var detail = await BuildDetailAsync(schedule);
        return detail;
    }

    [Route("/api/schedules/today")]
    [HttpGet]
    public async Task<List<ScheduleListDto>> GetTodayAsync()
    {
        // 「今天」按本地时区界定（东八区）：排课 StartTime 语义为本地时间、
        // 存储为 UTC——直接用 DateTime.UtcNow.Date 会把本地晚间的课划到次日而漏掉。
        // 取本地今日 0 点对应的 UTC 作为窗口起点，覆盖完整一天。
        var chinaToday = DateTime.UtcNow.AddHours(8).Date;
        var fromUtc = DateTime.SpecifyKind(chinaToday.AddHours(-8), DateTimeKind.Utc);
        var query = new ScheduleQueryInput
        {
            From = fromUtc,
            To = fromUtc.AddDays(1),
            Page = 1,
            PageSize = 100
        };

        var paged = await GetPagedAsync(query);
        return paged.Items;
    }

    /// <summary>日历视图（doc 30.2）</summary>
    [Route("/api/schedules/calendar")]
    [HttpGet]
    public async Task<List<CalendarItemDto>> GetCalendarAsync(
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromQuery] long? teacherId = null,
        [FromQuery] long? courseId = null,
        [FromQuery] string? teacherIds = null)
    {
        // ⚠️ PagedRequest.Take 对 PageSize>100 会「静默回退成 20」，
        // 这里原本直接写 PageSize=1000 → 实际只拿到按 StartTime 升序的**最早 20 条**，
        // 月视图/甘特图里靠近月底的课（含刚排的新课）会整段消失。
        // 改为按 100 条翻页累加，取满 total 为止。
        const int pageSize = 100;
        var all = new List<ScheduleListDto>();
        var total = 0;

        for (var page = 1; page <= 100; page++)
        {
            var query = new ScheduleQueryInput
            {
                    // from/to 若为带 Z 的 UTC 时刻，先换算为北京时间自然日，再取对应 UTC 起止边界
                From = DateTime.SpecifyKind((from.Kind == DateTimeKind.Utc ? from.AddHours(8).Date : from.Date).AddHours(-8), DateTimeKind.Utc),
                To = DateTime.SpecifyKind((to.Kind == DateTimeKind.Utc ? to.AddHours(8).Date : to.Date).AddDays(1).AddHours(-8), DateTimeKind.Utc),
                TeacherId = teacherId,
                TeacherIds = teacherIds,
                CourseId = courseId,
                Page = page,
                PageSize = pageSize
            };

            var paged = await GetPagedAsync(query);
            total = (int)paged.Total;
            all.AddRange(paged.Items);

            if (paged.Items.Count == 0 || all.Count >= total)
            {
                break;
            }
        }

        return all
            .GroupBy(x => ToChinaTime(x.StartTime).Date)
            .OrderBy(g => g.Key)
            .Select(g => new CalendarItemDto { Date = g.Key, Schedules = g.ToList() })
            .ToList();
    }



    /// <summary>挪课记录分页：谁（操作人）、何时（操作时间）、挪课前后的排课信息</summary>
    [Route("/api/schedules/reschedule-records")]
    [HttpGet]
    public async Task<PagedResult<RescheduleRecordDto>> GetRescheduleRecordsAsync([FromQuery] PagedRequest query)
    {
        RefAsync<int> total = 0;

        var stmt = _scheduleChangeLogRepo.AsQueryable()
            .InnerJoin<Schedule>((l, s) => l.ScheduleId == s.Id)
            .InnerJoin<Course>((l, s, c) => s.CourseId == c.Id)
            .LeftJoin<SysUser>((l, s, c, u) => l.OperatorId == u.Id)
            .Where((l, s, c, u) =>
                l.TenantId == CurrentUser.TenantId && l.IsDeleted == false &&
                l.ChangeType == (int)ScheduleChangeType.Reschedule);

        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && CurrentUser.GetTeacherId().HasValue)
            {
                var tid = CurrentUser.GetTeacherId()!.Value;
                stmt = stmt.Where((l, s, c, u) => s.TeacherId == tid);
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Student) && CurrentUser.StudentId.HasValue)
            {
                var sid = CurrentUser.StudentId.Value;
                stmt = stmt.Where((l, s, c, u) => SqlFunc.Subqueryable<ScheduleStudent>()
                    .Where(ss => ss.ScheduleId == s.Id && ss.StudentId == sid && ss.IsDeleted == false)
                    .Any());
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                if (childIds.Count == 0)
                {
                    stmt = stmt.Where((l, s, c, u) => false);
                }
                else
                {
                    stmt = stmt.Where((l, s, c, u) => SqlFunc.Subqueryable<ScheduleStudent>()
                        .Where(ss => ss.ScheduleId == s.Id && childIds.Contains(ss.StudentId) && ss.IsDeleted == false)
                        .Any());
                }
            }
            else
            {
                stmt = stmt.Where((l, s, c, u) => false);
            }
        }

        var items = await stmt
            .OrderByDescending((l, s, c, u) => l.CreatedTime)
            .Select((l, s, c, u) => new RescheduleRecordDto
            {
                Id = l.Id,
                ScheduleId = l.ScheduleId,
                ScheduleNo = s.ScheduleNo,
                CourseName = c.CourseName,
                OperatorName = u.Nickname,
                OldStartTime = l.OldStartTime,
                OldEndTime = l.OldEndTime,
                NewStartTime = l.NewStartTime,
                NewEndTime = l.NewEndTime,
                OldLocation = l.OldLocation,
                NewLocation = l.NewLocation,
                Reason = l.Reason,
                CreatedTime = l.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<RescheduleRecordDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    private async Task FillStudentsAsync(List<ScheduleListDto> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        var scheduleIds = items.Select(x => x.Id).ToList();

        var rows = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Student>((ss, s) => ss.StudentId == s.Id)
            .LeftJoin<SysUser>((ss, s, u) => s.UserId == u.Id && u.IsDeleted == false)
            .Where((ss, s, u) => scheduleIds.Contains(ss.ScheduleId) && ss.TenantId == CurrentUser.TenantId && ss.IsDeleted == false)
            .Select((ss, s, u) => new
            {
                ss.ScheduleId,
                StudentId = s.Id,
                s.StudentNo,
                s.RealName,
                s.Gender,
                AvatarUrl = u.AvatarUrl,
                s.Grade,
                s.SchoolName,
                s.Mobile,
                ScheduleStudentStatus = ss.Status
            })
            .ToListAsync();

        var signedRows = await _attendanceRepo.AsQueryable()
            .Where(a => scheduleIds.Contains(a.ScheduleId) &&
                        a.TenantId == CurrentUser.TenantId &&
                        a.Status == (int)AttendanceStatus.Present &&
                        a.IsDeleted == false)
            .Select(a => a.ScheduleId)
            .ToListAsync();
        var signedMap = signedRows.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

        foreach (var item in items)
        {
            item.Students = rows
                .Where(r => r.ScheduleId == item.Id)
                .Select(r => new StudentSimpleDto
                {
                    Id = r.StudentId,
                    StudentNo = r.StudentNo,
                    RealName = r.RealName,
                    Gender = r.Gender,
                    AvatarUrl = r.AvatarUrl,
                    Grade = r.Grade,
                    SchoolName = r.SchoolName,
                    Mobile = r.Mobile
                })
                .ToList();
            item.StudentCount = item.Students.Count;
            item.SignedCount = signedMap.TryGetValue(item.Id, out var sc) ? sc : 0;
        }
    }

    private async Task<ScheduleDetailDto> BuildDetailAsync(Schedule schedule)
    {
        var course = await _courseRepo.AsQueryable()
            .Where(x => x.Id == schedule.CourseId)
            .Select(x => new { x.CourseName, x.Subject })
            .FirstAsync();

        var teacherName = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == schedule.TeacherId)
            .Select(x => x.RealName)
            .FirstAsync();

        var detail = new ScheduleDetailDto
        {
            Id = schedule.Id,
            ScheduleNo = schedule.ScheduleNo,
            CourseId = schedule.CourseId,
            CourseName = course?.CourseName ?? string.Empty,
            CourseSubject = course?.Subject,
            TeacherId = schedule.TeacherId,
            TeacherName = teacherName ?? string.Empty,
            StartTime = schedule.StartTime,
            EndTime = schedule.EndTime,
            Location = schedule.Location,
            Status = schedule.Status,
            SourceType = schedule.SourceType,
            ParentScheduleId = schedule.ParentScheduleId,
            RuleId = schedule.RuleId,
            ActualStartTime = schedule.ActualStartTime,
            ActualEndTime = schedule.ActualEndTime,
            Remark = schedule.Remark
        };

        detail.StudentDetails = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Student>((ss, s) => ss.StudentId == s.Id)
            .LeftJoin<Attendance>((ss, s, a) => a.ScheduleId == ss.ScheduleId && a.StudentId == ss.StudentId && a.IsDeleted == false)
            .Where((ss, s, a) => ss.ScheduleId == schedule.Id && ss.TenantId == CurrentUser.TenantId && ss.IsDeleted == false)
            .Select((ss, s, a) => new ScheduleStudentDto
            {
                StudentId = s.Id,
                RealName = s.RealName,
                Status = ss.Status,
                AttendanceStatus = SqlFunc.IsNull(a.Status, 0),
                SignInTime = a.SignInTime,
                SignInType = SqlFunc.IsNull(a.SignInType, 0)
            })
            .ToListAsync();

        detail.Students = detail.StudentDetails
            .Select(x => new StudentSimpleDto { Id = x.StudentId, RealName = x.RealName })
            .ToList();
        detail.StudentCount = detail.Students.Count;

        // 签到进度口径与列表一致：只计「正常」签到（此前漏赋值 → 详情弹窗进度恒为 0/N，
        // 学生在小程序扫码签到了 web 课程详情也看不到变化）
        detail.SignedCount = await _attendanceRepo.AsQueryable()
            .Where(x => x.ScheduleId == schedule.Id && x.TenantId == CurrentUser.TenantId &&
                        x.Status == (int)AttendanceStatus.Present && x.IsDeleted == false)
            .CountAsync();

        detail.ChangeLogs = await _scheduleChangeLogRepo.AsQueryable()
            .LeftJoin<SysUser>((l, u) => l.OperatorId == u.Id)
            .Where((l, u) => l.ScheduleId == schedule.Id && l.TenantId == CurrentUser.TenantId && l.IsDeleted == false)
            .OrderByDescending((l, u) => l.CreatedTime)
            .Select((l, u) => new ScheduleChangeLogDto
            {
                ChangeType = l.ChangeType,
                OldStartTime = l.OldStartTime,
                NewStartTime = l.NewStartTime,
                OldEndTime = l.OldEndTime,
                NewEndTime = l.NewEndTime,
                OldLocation = l.OldLocation,
                NewLocation = l.NewLocation,
                Reason = l.Reason,
                OperatorName = u.Nickname,
                CreatedTime = l.CreatedTime
            })
            .ToListAsync();

        foreach (var log in detail.ChangeLogs)
        {
            // 走 EnumDisplay：直接 ToString() 会得到 Create / Reschedule 这类英文枚举名，
            // 小程序「变更记录」是原样渲染这个字段的，用户看到的就是英文（见 EnumDisplay 注释）。
            log.ChangeTypeName = EnumDisplay.ChangeTypeText(log.ChangeType);
        }

        // 回填本课次每位学生的剩余课时/总课时
        var stuIds = detail.StudentDetails.Select(x => x.StudentId).Distinct().ToList();
        if (stuIds.Count > 0)
        {
            var accounts = await _studentCourseAccountRepo.AsQueryable()
                .Where(a => a.TenantId == CurrentUser.TenantId &&
                            a.CourseId == schedule.CourseId &&
                            stuIds.Contains(a.StudentId) &&
                            a.IsDeleted == false)
                .Select(a => new { a.StudentId, a.RemainingHours, a.TotalHours })
                .ToListAsync();
            var accMap = accounts
                .GroupBy(x => x.StudentId)
                .ToDictionary(g => g.Key, g => g.First());
            foreach (var sd in detail.StudentDetails)
            {
                if (accMap.TryGetValue(sd.StudentId, out var acc))
                {
                    sd.RemainingHours = acc.RemainingHours;
                    sd.TotalHours = acc.TotalHours;
                }
            }
        }

        // 回填本课次已布置的作业（用于防止重复布置 + 小程序课次详情直达作业）
        var hw = await _sqlSugarClient.Queryable<Homework>()
            .Where(h => h.TenantId == CurrentUser.TenantId && h.ScheduleId == schedule.Id && h.IsDeleted == false)
            .OrderByDescending(h => h.CreatedTime)
            .FirstAsync();
        if (hw is not null)
        {
            var hwStudents = await _sqlSugarClient.Queryable<HomeworkStudent>()
                .Where(hs => hs.HomeworkId == hw.Id && hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
                .Select(hs => hs.Status)
                .ToListAsync();
            detail.Homework = new ScheduleHomeworkBriefDto
            {
                Id = hw.Id,
                Title = hw.Title,
                Content = hw.Content,
                Deadline = hw.Deadline,
                ScoreEnabled = hw.ScoreEnabled,
                MaxScore = hw.MaxScore,
                StudentCount = hwStudents.Count,
                SubmittedCount = hwStudents.Count(st => st >= (int)HomeworkStudentStatus.Submitted),
                ReviewedCount = hwStudents.Count(st => st >= (int)HomeworkStudentStatus.Reviewed)
            };

            var hwFiles = await _sqlSugarClient.Queryable<HomeworkFile>()
                .InnerJoin<FileResource>((hf, fr) => hf.FileId == fr.Id)
                .Where((hf, fr) => hf.HomeworkId == hw.Id && hf.IsDeleted == false && fr.IsDeleted == false)
                .OrderBy((hf, fr) => hf.SortNo)
                .Select((hf, fr) => new
                {
                    fr.Id,
                    fr.FileName,
                    fr.FileUrl,
                    fr.FileKey,
                    fr.MimeType,
                    fr.Size
                })
                .ToListAsync();

            foreach (var f in hwFiles)
            {
                detail.Homework.Files.Add(new ScheduleHomeworkFileDto
                {
                    Id = f.Id,
                    FileName = f.FileName,
                    FileUrl = f.FileUrl,
                    ViewUrl = await _storage.PresignGetAsync(f.FileKey),
                    MimeType = f.MimeType,
                    Size = f.Size
                });
            }
        }

        // 回填本课次学习反馈（家长/学生视角仅看本人或绑定孩子的反馈）
        var fbStmt = _sqlSugarClient.Queryable<StudyRecord>()
            .InnerJoin<Student>((sr, s) => sr.StudentId == s.Id)
            .LeftJoin<Teacher>((sr, s, t) => sr.TeacherId == t.Id)
            .Where((sr, s, t) => sr.TenantId == CurrentUser.TenantId && sr.ScheduleId == schedule.Id && sr.IsDeleted == false);

        var isAdminOrTeacher = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) || CurrentUser.IsInRole(AppConstants.Role.Teacher);
        if (!isAdminOrTeacher)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                fbStmt = childIds.Count == 0
                    ? fbStmt.Where((sr, s, t) => false)
                    : fbStmt.Where((sr, s, t) => childIds.Contains(sr.StudentId));
            }
            else
            {
                // 学生账号即使 JWT 缺 student_id Claim 也必须反查档案过滤，禁止泄露全班反馈
                var sid = await _dataScope.RequireStudentIdAsync();
                fbStmt = fbStmt.Where((sr, s, t) => sr.StudentId == sid);
            }
        }

        detail.Feedbacks = await fbStmt
            .OrderByDescending((sr, s, t) => sr.CreatedTime)
            .Select((sr, s, t) => new ScheduleFeedbackDto
            {
                Id = sr.Id,
                StudentId = sr.StudentId,
                StudentName = s.RealName,
                TeacherName = t.RealName ?? string.Empty,
                Rating = sr.Rating,
                HasFlower = sr.HasFlower,
                Summary = sr.Summary,
                Performance = sr.Performance,
                Weakness = sr.Weakness,
                NextPlan = sr.NextPlan,
                CreatedTime = sr.CreatedTime
            })
            .ToListAsync();

        var fbByStudent = detail.Feedbacks
            .GroupBy(f => f.StudentId)
            .ToDictionary(g => g.Key, g => g.First());
        foreach (var sd in detail.StudentDetails)
        {
            if (fbByStudent.TryGetValue(sd.StudentId, out var fb))
            {
                sd.FeedbackId = fb.Id;
                sd.FeedbackRating = fb.Rating;
                sd.FeedbackHasFlower = fb.HasFlower;
            }
        }

        return detail;
    }

    private async Task<ISugarQueryable<Schedule, Course, Teacher>> BuildScheduleQueryAsync(ScheduleQueryInput query)
    {
        DateTime? fromUtc = query.From.HasValue
            ? (query.From.Value.Kind == DateTimeKind.Utc
                ? query.From.Value
                : DateTime.SpecifyKind(query.From.Value.Date.AddHours(-8), DateTimeKind.Utc))
            : null;
        DateTime? toUtc = query.To.HasValue
            ? (query.To.Value.Kind == DateTimeKind.Utc
                ? (query.To.Value.TimeOfDay == TimeSpan.Zero
                    ? DateTime.SpecifyKind(query.To.Value.Date.AddDays(1).AddHours(-8), DateTimeKind.Utc)
                    : query.To.Value)
                : (query.To.Value.TimeOfDay == TimeSpan.Zero
                    ? DateTime.SpecifyKind(query.To.Value.Date.AddDays(1).AddHours(-8), DateTimeKind.Utc)
                    : query.To.Value.ToUtc()))
            : null;

        var keyword = query.Keyword?.Trim();

        var stmt = _scheduleRepo.AsQueryable()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((s, c, t) => s.TeacherId == t.Id)
            .Where((s, c, t) => s.TenantId == CurrentUser.TenantId && s.IsDeleted == false)
            .WhereIF(fromUtc.HasValue, (s, c, t) => s.StartTime >= fromUtc!.Value)
            .WhereIF(toUtc.HasValue, (s, c, t) => s.StartTime < toUtc!.Value)
            .WhereIF(!string.IsNullOrWhiteSpace(keyword), (s, c, t) =>
                c.CourseName.Contains(keyword!) ||
                s.ScheduleNo.Contains(keyword!) ||
                t.RealName.Contains(keyword!) ||
                (s.Location != null && s.Location.Contains(keyword!)))
            .WhereIF(query.CourseId.HasValue, (s, c, t) => s.CourseId == query.CourseId!.Value)
            .WhereIF(query.Status.HasValue, (s, c, t) => s.Status == query.Status!.Value);

        var filterTeacherIds = ParseLongIds(query.TeacherIds, query.TeacherId);
        if (filterTeacherIds.Count > 0)
        {
            stmt = stmt.Where((s, c, t) => filterTeacherIds.Contains(s.TeacherId));
        }

        // 数据权限（doc 37/38）：先确定「本次要看的那个学生」，再决定范围。
        // 家长/学生传了 studentId 时必须校验归属，否则会越权看到别人的课表。
        if (query.StudentId.HasValue &&
            (CurrentUser.IsInRole(AppConstants.Role.Parent) || CurrentUser.IsInRole(AppConstants.Role.Student)))
        {
            var scopedStudentId = await _dataScope.ResolveScopedStudentIdAsync(query.StudentId);
            stmt = stmt.Where((s, c, t) => SqlFunc.Subqueryable<ScheduleStudent>()
                .Where(ss => ss.ScheduleId == s.Id && ss.StudentId == scopedStudentId && ss.IsDeleted == false)
                .Any());

            return stmt;
        }

        var filterStudentIds = ParseLongIds(query.StudentIds, query.StudentId);
        if (filterStudentIds.Count > 0)
        {
            // 先查 scheduleIds 再 IN 过滤，规避 SqlSugar+PgSQL Subqueryable 内 Contains 异常
            var matchedScheduleIds = await _scheduleStudentRepo.AsQueryable()
                .Where(ss => ss.TenantId == CurrentUser.TenantId
                    && filterStudentIds.Contains(ss.StudentId)
                    && ss.IsDeleted == false
                    && ss.Status != (int)ScheduleStudentStatus.Removed)
                .Select(ss => ss.ScheduleId)
                .Distinct()
                .ToListAsync();
            if (matchedScheduleIds.Count == 0)
            {
                stmt = stmt.Where((s, c, t) => false);
            }
            else
            {
                stmt = stmt.Where((s, c, t) => matchedScheduleIds.Contains(s.Id));
            }
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsSuperAdmin && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) && CurrentUser.GetTeacherId().HasValue)
        {
            var teacherId = CurrentUser.GetTeacherId()!.Value;
            stmt = stmt.Where((s, c, t) => s.TeacherId == teacherId);
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Student))
        {
            var studentId = await _dataScope.RequireStudentIdAsync();
            var myScheduleIds = await _scheduleStudentRepo.AsQueryable()
                .Where(ss => ss.TenantId == CurrentUser.TenantId && ss.StudentId == studentId && ss.IsDeleted == false)
                .Select(ss => ss.ScheduleId)
                .Distinct()
                .ToListAsync();
            if (myScheduleIds.Count == 0)
            {
                stmt = stmt.Where((s, c, t) => false);
            }
            else
            {
                stmt = stmt.Where((s, c, t) => myScheduleIds.Contains(s.Id));
            }
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            // 家长：只返回自己孩子的课次（改用先查 scheduleIds 再 IN 过滤，规避 SqlSugar+PgSQL Subqueryable 内 Contains 异常）
            var childIds = await _dataScope.GetMyChildIdsAsync();
            if (childIds.Count == 0)
            {
                stmt = stmt.Where((s, c, t) => false);
            }
            else
            {
                var childScheduleIds = await _scheduleStudentRepo.AsQueryable()
                    .Where(ss => ss.TenantId == CurrentUser.TenantId && childIds.Contains(ss.StudentId) && ss.IsDeleted == false)
                    .Select(ss => ss.ScheduleId)
                    .Distinct()
                    .ToListAsync();
                if (childScheduleIds.Count == 0)
                {
                    stmt = stmt.Where((s, c, t) => false);
                }
                else
                {
                    stmt = stmt.Where((s, c, t) => childScheduleIds.Contains(s.Id));
                }
            }
        }

        return stmt;
    }

    /// <summary>
    /// 学生 / 家长请假申请（doc 13；2026-09 需求三）。
    /// 学生本人申请且绑定了父母 → 先建父母确认单（Pending），父母同意后才落请假单并通知教师；
    /// 家长代请假 / 未绑定父母 → 直接落请假单通知教师（原有链路）。
    /// </summary>
    [Route("/api/schedules/{id:long}/leave")]
    [HttpPost]
    [OperationLog("Schedule", "Leave")]
    public async Task<LeaveApplyResultDto> ApplyLeaveAsync(long id, [FromBody] LeaveInput input)
    {
        var scheduleId = id;
        var schedule = await GetOwnedAsync(scheduleId);
        if (schedule.Status == (int)ScheduleStatus.Cancelled)
        {
            throw BusinessException.StatusInvalid("课程已取消，不能请假");
        }

        long studentId;
        var byStudent = false;
        if (CurrentUser.IsInRole(AppConstants.Role.Student) || (CurrentUser.GetTeacherId() is null && CurrentUser.StudentId.HasValue))
        {
            studentId = await _dataScope.RequireStudentIdAsync();
            byStudent = true;
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            // 家长可以代孩子请假（与「签到」的只读旁观不同，请假是家长被允许的行为），
            // 但只能针对**自己绑定的孩子**——否则传任意 StudentId 就能给别人的孩子请假。
            var requested = input.StudentId ?? throw BusinessException.Param("请选择请假学生");
            if (!await _dataScope.IsMyChildAsync(requested))
            {
                throw BusinessException.Forbidden("只能为自己绑定的孩子提交请假");
            }

            studentId = requested;
        }
        else
        {
            studentId = input.StudentId ?? throw BusinessException.Param("请选择请假学生");
        }

        // 学生必须在该课次的名单里，否则等于给不相干的课程请假
        var inSchedule = await _scheduleStudentRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == scheduleId && x.StudentId == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
        if (!inSchedule)
        {
            throw BusinessException.Param("该学生不在本次课程的名单中");
        }

        var exists = await _leaveRequestRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == scheduleId && x.StudentId == studentId &&
                           x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                           x.Status == (int)LeaveRequestStatus.Pending);

        if (exists)
        {
            throw new BusinessException(ErrorCode.LeaveStatusInvalid, "该学生已提交请假申请，请勿重复提交");
        }

        // 需求三：学生本人申请且绑定了父母 → 先送父母确认（家长代请假不需要孩子确认，直达教师端）
        if (byStudent)
        {
            var parentUserIds = await _parentLookup.GetParentUserIdsAsync(studentId);
            if (parentUserIds.Count > 0)
            {
                var confirmation = await GetOrCreateLeaveConfirmationAsync(schedule, studentId, input.Reason, parentUserIds);
                return new LeaveApplyResultDto
                {
                    ConfirmationId = confirmation.Id,
                    NeedParentConfirm = true,
                    Message = "已提交父母确认，父母同意后老师才能收到"
                };
            }
        }

        var leaveId = await InternalCreateLeaveAsync(schedule, studentId, input.Reason, CurrentUser.UserId);

        return new LeaveApplyResultDto
        {
            LeaveId = leaveId,
            Message = "已提交，等待老师审批"
        };
    }

    /// <summary>查/建「请假」父母确认单（同课次同学生只允许一张 Pending，重复申请直接报错）</summary>
    private async Task<ParentConfirmation> GetOrCreateLeaveConfirmationAsync(
        Schedule schedule, long studentId, string reason, List<long> parentUserIds)
    {
        var pending = await _parentConfirmationRepo.AsQueryable()
            .Where(x => x.BizType == (int)ParentConfirmBizType.LeaveRequest &&
                        x.BizId == schedule.Id && x.StudentId == studentId &&
                        x.Status == (int)ParentConfirmStatus.Pending &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        if (pending is not null)
        {
            throw new BusinessException(ErrorCode.LeaveStatusInvalid, "已提交请假，等待父母确认，请勿重复提交");
        }

        var studentName = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.RealName)
            .FirstAsync();

        pending = new ParentConfirmation
        {
            StudentId = studentId,
            ApplicantId = CurrentUser.UserId,
            BizType = (int)ParentConfirmBizType.LeaveRequest,
            BizId = schedule.Id,
            Summary = $"{studentName} 申请确认 {ToChinaTime(schedule.StartTime):yyyy-MM-dd HH:mm} 课程请假",
            Payload = reason,
            Status = (int)ParentConfirmStatus.Pending
        };
        CurrentUser.FillCreate(pending, CurrentUser.TenantId, CurrentUser.UserId);
        pending.Id = await _parentConfirmationRepo.Insertable(pending).ExecuteReturnBigIdentityAsync();

        await _messageWriter.SendToManyAsync(
            CurrentUser.TenantId,
            parentUserIds,
            MessageType.Leave,
            "待确认：请假申请",
            $"{pending.Summary}，请到「确认中心」处理",
            RelatedType.Schedule,
            schedule.Id);

        return pending;
    }

    /// <summary>
    /// 落请假单 + 通知任课老师。
    /// ApplyLeaveAsync 直达分支与「父母确认通过」（ParentConfirmationService）共用：
    /// 确认通过时 handler 是家长，ApplicantId 必须保留原申请人。
    /// </summary>
    [NonAction]
    public async Task<long> InternalCreateLeaveAsync(Schedule schedule, long studentId, string reason, long applicantId)
    {
        // 双保险：直达分支与确认通过并发时防止重复落单
        var exists = await _leaveRequestRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == schedule.Id && x.StudentId == studentId &&
                           x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                           x.Status == (int)LeaveRequestStatus.Pending);
        if (exists)
        {
            throw new BusinessException(ErrorCode.LeaveStatusInvalid, "该学生已提交请假申请，请勿重复提交");
        }

        var leave = new LeaveRequest
        {
            ScheduleId = schedule.Id,
            StudentId = studentId,
            ApplicantId = applicantId,
            Reason = reason,
            Status = (int)LeaveRequestStatus.Pending
        };
        CurrentUser.FillCreate(leave, CurrentUser.TenantId, CurrentUser.UserId);

        var leaveId = await _leaveRequestRepo.Insertable(leave).ExecuteReturnBigIdentityAsync();

        // 通知任课老师：老师端「消息中心」收到站内信后即可去「请假审批」处理。
        var studentName = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.RealName)
            .FirstAsync();

        var teacherUserId = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == schedule.TeacherId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.UserId)
            .FirstAsync();

        if (teacherUserId != 0)
        {
            await _messageWriter.SendAsync(
                CurrentUser.TenantId,
                teacherUserId,
                MessageType.Leave,
                "收到请假申请",
                $"{studentName} 提交了 {ToChinaTime(schedule.StartTime):yyyy-MM-dd HH:mm} 课程的请假申请，原因：{reason}",
                RelatedType.LeaveRequest,
                leaveId);
        }

        return leaveId;
    }

    /// <summary>请假审批（doc 13）</summary>
    [Route("/api/schedules/leave-requests/{requestId:long}/approve")]
    [HttpPost]
    [OperationLog("Schedule", "ApproveLeave")]
    public async Task<bool> ApproveLeaveRequestAsync(long requestId, [FromBody] LeaveApproveInput input)
    {
        // ⚠️ 审批主体必须是「老师 / 管理员」白名单。
        // 不能写成「非学生」：家长同属「非学生」，取反会把家长放行 ——
        // 于是家长能批自己刚提交的请假申请（自审自批），学生会同理越过老师。
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师可审批请假申请");
        }

        var leave = await _leaveRequestRepo.AsQueryable()
            .Where(x => x.Id == requestId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("请假记录不存在");

        // 老师只能审批自己课次上的请假（管理员不受此限），避免猜 id 审批同事的课
        if (!CurrentUser.IsSuperAdmin && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) && CurrentUser.GetTeacherId().HasValue)
        {
            var ownTeacherId = CurrentUser.GetTeacherId()!.Value;
            var owned = await _scheduleRepo.AsQueryable()
                .AnyAsync(x => x.Id == leave.ScheduleId && x.TeacherId == ownTeacherId &&
                               x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
            if (!owned)
            {
                throw BusinessException.Forbidden("只能审批自己课程的请假申请");
            }
        }

        if (leave.Status != (int)LeaveRequestStatus.Pending)
        {
            throw new BusinessException(ErrorCode.LeaveStatusInvalid, "请假申请已处理");
        }

        leave.Status = input.Approved ? (int)LeaveRequestStatus.Approved : (int)LeaveRequestStatus.Rejected;
        leave.ApproverId = CurrentUser.UserId;
        leave.ApproveTime = DateTime.UtcNow;
        leave.ApproveRemark = input.ApproveRemark;
        CurrentUser.FillUpdate(leave, CurrentUser.UserId);

        var schedule = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == leave.ScheduleId && x.TenantId == CurrentUser.TenantId)
            .FirstAsync();

        if (input.Approved && schedule?.Status == (int)ScheduleStatus.Completed)
        {
            throw BusinessException.StatusInvalid("课程已结束，无法审批请假，请在考勤中手动调整");
        }

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            await _leaveRequestRepo.Updateable(leave)
                .UpdateColumns(x => new
                {
                    x.Status, x.ApproverId, x.ApproveTime, x.ApproveRemark, x.UpdatedTime, x.UpdatedUserId
                })
                .ExecuteCommandAsync();

            if (input.Approved && schedule is not null)
            {
                // ScheduleStudent.Status = Leave、Attendance.Status = Leave
                await _scheduleStudentRepo.Updateable()
                    .SetColumns(x => x.Status == (int)ScheduleStudentStatus.Leave)
                    .Where(x => x.ScheduleId == leave.ScheduleId && x.StudentId == leave.StudentId &&
                                x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                    .ExecuteCommandAsync();

                await EnsureAttendanceRowAsync(leave.ScheduleId, leave.StudentId);
                await _attendanceRepo.Updateable()
                    .SetColumns(x => x.Status == (int)AttendanceStatus.Leave)
                    .Where(x => x.ScheduleId == leave.ScheduleId && x.StudentId == leave.StudentId &&
                                x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                    .ExecuteCommandAsync();

                await _messageWriter.SendToStudentAsync(
                    CurrentUser.TenantId,
                    leave.StudentId,
                    MessageType.Leave,
                    "请假已通过",
                    $"{ToChinaTime(schedule.StartTime):yyyy-MM-dd HH:mm} 的课程请假已通过",
                    RelatedType.Schedule,
                    leave.ScheduleId);
            }
            else
            {
                await _messageWriter.SendToStudentAsync(
                    CurrentUser.TenantId,
                    leave.StudentId,
                    MessageType.Leave,
                    "请假被拒绝",
                    input.ApproveRemark ?? "老师拒绝了本次请假",
                    RelatedType.LeaveRequest,
                    leave.Id);
            }
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        // 微信订阅消息：请假审批结果（学生 + 家长）
        if (schedule is not null)
        {
            var courseName = await _courseRepo.AsQueryable()
                .Where(x => x.Id == schedule.CourseId && x.TenantId == CurrentUser.TenantId)
                .Select(x => x.CourseName)
                .FirstAsync();
            var stuInfo = await _studentRepo.AsQueryable()
                .Where(x => x.Id == leave.StudentId && x.TenantId == CurrentUser.TenantId)
                .Select(x => new { x.UserId, x.RealName })
                .FirstAsync();

            var leaveWxData = new Dictionary<string, object>
            {
                ["thing6"] = WeChatTemplateValue.Thing(courseName, "请假审批"),
                ["thing49"] = WeChatTemplateValue.Thing(stuInfo?.RealName, "学员"),
                ["phrase1"] = WeChatTemplateValue.Phrase(input.Approved ? "请假已通过" : "请假已驳回"),
                ["time52"] = WeChatTemplateValue.Time(ToChinaTime(schedule.StartTime)),
                ["thing20"] = WeChatTemplateValue.Thing(input.ApproveRemark, input.Approved ? "请假申请已批准" : "请假申请未通过")
            };
            var leavePage = $"pages/lesson-detail/lesson-detail?id={schedule.Id}";
            if (stuInfo?.UserId is > 0)
            {
                await _messageWriter.SendWeChatSubscribeAsync(
                    CurrentUser.TenantId,
                    [stuInfo.UserId.Value],
                    AppConstants.TemplateCode.AttendanceResult,
                    leaveWxData,
                    page: leavePage);
            }
            await _messageWriter.SendWeChatSubscribeToParentsAsync(
                CurrentUser.TenantId,
                [leave.StudentId],
                AppConstants.TemplateCode.AttendanceResult,
                leaveWxData,
                page: leavePage);
        }

            return true;
    }

    [Route("/api/schedules/leave-requests")]
    [HttpGet]
    public async Task<PagedResult<LeaveRequestDto>> GetLeaveRequestsAsync([FromQuery] PagedRequest query, [FromQuery] int? status = null)
    {
        RefAsync<int> total = 0;

        var stmt = _leaveRequestRepo.AsQueryable()
            .InnerJoin<Schedule>((lr, s) => lr.ScheduleId == s.Id)
            .InnerJoin<Course>((lr, s, c) => s.CourseId == c.Id)
            .InnerJoin<Student>((lr, s, c, st) => lr.StudentId == st.Id)
            .Where((lr, s, c, st) => lr.TenantId == CurrentUser.TenantId && lr.IsDeleted == false)
            .WhereIF(status.HasValue, (lr, s, c, st) => lr.Status == status!.Value);

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsAdmin && CurrentUser.GetTeacherId().HasValue)
        {
            var teacherId = CurrentUser.GetTeacherId()!.Value;
            stmt = stmt.Where((lr, s, c, st) => s.TeacherId == teacherId);
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Student) && !CurrentUser.IsAdmin)
        {
            var studentId = await _dataScope.RequireStudentIdAsync();
            stmt = stmt.Where((lr, s, c, st) => lr.StudentId == studentId);
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            // 家长只能看到自己绑定孩子的请假（不加这段会返回全租户的请假记录）
            var childIds = await _dataScope.GetMyChildIdsAsync();
            if (childIds.Count == 0)
            {
                return new PagedResult<LeaveRequestDto>
                {
                    Items = new List<LeaveRequestDto>(),
                    Page = query.Page,
                    PageSize = query.Take,
                    Total = 0
                };
            }

            stmt = stmt.Where((lr, s, c, st) => childIds.Contains(lr.StudentId));
        }

        var items = await stmt
            .OrderByDescending((lr, s, c, st) => lr.CreatedTime)
            .Select((lr, s, c, st) => new LeaveRequestDto
            {
                Id = lr.Id,
                ScheduleId = lr.ScheduleId,
                ScheduleStartTime = s.StartTime,
                StudentId = lr.StudentId,
                StudentName = st.RealName,
                CourseName = c.CourseName,
                Reason = lr.Reason ?? string.Empty,
                Status = lr.Status,
                ApproveRemark = lr.ApproveRemark,
                CreatedTime = lr.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<LeaveRequestDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>当前家长绑定的孩子 Id（启用状态）</summary>
    /// <summary>「请假审批」主体白名单：仅老师与管理员（家长 / 学生一律拒绝）</summary>
    private bool IsTeacherOrAdmin() => CurrentUser.IsAdminOrTeacher;

    /// <summary>补课：为请假/缺课学生补一次课（doc 7.20）</summary>
    [Route("/api/schedules/{id:long}/makeup")]
    [HttpPost]
    [OperationLog("Schedule", "Makeup")]
    public async Task<CreateScheduleResultDto> MakeupAsync(long id, [FromBody] MakeupInput input)
    {
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师或管理员可安排补课");
        }

        if (input.StudentId <= 0)
        {
            throw BusinessException.Param("请选择需要补课的学员");
        }

        var studentExists = await _sqlSugarClient.Queryable<Student>()
            .AnyAsync(s => s.Id == input.StudentId && s.TenantId == CurrentUser.TenantId && s.IsDeleted == false);
        if (!studentExists)
        {
            throw BusinessException.NotFound("补课学员不存在或不属于当前机构");
        }

        var scheduleId = id;
        ValidateTimeRange(input.NewStartTime, input.NewEndTime);

        var original = await GetOwnedAsync(scheduleId);
        var start = input.NewStartTime.ToUtc();
        var end = input.NewEndTime.ToUtc();

        await using var handle = await _lock.LockAsync(
            BuildLockKey(original.TeacherId, start),
            TimeSpan.FromSeconds(10));

        if (!handle.Acquired)
        {
            throw new BusinessException(ErrorCode.ScheduleConflict, "排课操作过于频繁，请稍后重试");
        }

        await EnsureNoConflictAsync(original.TeacherId, start, end, null, new List<long> { input.StudentId });

        var schedule = new Schedule
        {
            TeacherId = original.TeacherId,
            CourseId = original.CourseId,
            ScheduleNo = GenerateScheduleNo(),
            StartTime = start,
            EndTime = end,
            Location = input.Location ?? original.Location,
            Status = (int)ScheduleStatus.Scheduled,
            SourceType = (int)ScheduleSourceType.Makeup,
            ParentScheduleId = original.Id,
            Remark = input.Reason
        };
        CurrentUser.FillCreate(schedule, CurrentUser.TenantId, CurrentUser.UserId);

        var makeup = new MakeupRecord
        {
            OriginalScheduleId = original.Id,
            StudentId = input.StudentId,
            Reason = input.Reason,
            Status = (int)MakeupStatus.Pending
        };
        CurrentUser.FillCreate(makeup, CurrentUser.TenantId, CurrentUser.UserId);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            schedule.Id = await _scheduleRepo.Insertable(schedule).ExecuteReturnBigIdentityAsync();
            makeup.MakeupScheduleId = schedule.Id;
            await _makeupRecordRepo.Insertable(makeup).ExecuteCommandAsync();

            await SyncStudentsAsync(schedule, [input.StudentId]);
            await ScheduleRemindersAsync(schedule);
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        return new CreateScheduleResultDto { ScheduleId = schedule.Id, ScheduleNo = schedule.ScheduleNo };
    }

    /// <summary>结束本节课（doc 41）</summary>
    /// <summary>
    /// 开始上课（doc 30.4）：Scheduled → InProgress，记录实际开始时间。
    /// 开始前学生自助签到被闸门挡住（见 AttendanceService.EnsureScheduleSignable）。
    /// </summary>
    [Route("/api/schedules/{id:long}/start")]
    [HttpPost]
    [OperationLog("Schedule", "Start")]
    public async Task<bool> StartScheduleAsync(long id)
    {
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师或管理员可开始上课");
        }

        var schedule = await GetOwnedAsync(id);

        // 幂等：已在进行中直接返回，重复点击「开始上课」不报错
        if (schedule.Status == (int)ScheduleStatus.InProgress)
        {
            return true;
        }

        if (schedule.Status != (int)ScheduleStatus.Scheduled)
        {
            throw BusinessException.StatusInvalid("只有待上课的课次可以开始上课");
        }

        var now = DateTime.UtcNow;
        schedule.Status = (int)ScheduleStatus.InProgress;
        schedule.ActualStartTime ??= now;
        CurrentUser.FillUpdate(schedule, CurrentUser.UserId);

        await _scheduleRepo.Updateable(schedule)
            .UpdateColumns(x => new { x.Status, x.ActualStartTime, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        await WriteChangeLogAsync(schedule, ScheduleChangeType.Update, null, null, "开始上课");

        await NotifyParentsOfScheduleAsync(schedule, "课程已开始", $"「{await GetCourseNameAsync(schedule.CourseId)}」已开始上课，请留意孩子的课堂动态");
            return true;
    }

    /// <summary>把课次动作（新排课/开始上课/结束上课）同时推给该课次所有学生账号（如有）与家长账号</summary>
    private async Task NotifyParentsOfScheduleAsync(Schedule schedule, string title, string content)
    {
        var studentIds = await _scheduleStudentRepo.AsQueryable()
            .Where(x => x.ScheduleId == schedule.Id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.StudentId)
            .ToListAsync();

        if (studentIds.Count == 0)
        {
            return;
        }

        await _messageWriter.SendToStudentsAsync(
            CurrentUser.TenantId, studentIds, MessageType.ScheduleChange, title, content, RelatedType.Schedule, schedule.Id);
        await _messageWriter.SendToParentsOfStudentsAsync(
            CurrentUser.TenantId, studentIds, MessageType.ScheduleChange, title, content, RelatedType.Schedule, schedule.Id);
    }

    private async Task<string> GetCourseNameAsync(long courseId)
        => await _courseRepo.AsQueryable()
            .Where(x => x.Id == courseId)
            .Select(x => x.CourseName)
            .FirstAsync() ?? "课程";

    [Route("/api/schedules/{id:long}/complete")]
    [HttpPost]
    [OperationLog("Schedule", "Complete")]
    public async Task<bool> CompleteScheduleAsync(long id, [FromBody] ScheduleCompleteInput? input)
    {
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师或管理员可结束课程");
        }

        input ??= new ScheduleCompleteInput();

        await using var completeLock = await _lock.LockAsync(
            $"schedule:complete:{CurrentUser.TenantId}:{id}",
            TimeSpan.FromSeconds(15));
        if (!completeLock.Acquired)
        {
            throw BusinessException.StatusInvalid("课程正在结课处理中，请稍候");
        }

        var schedule = await GetOwnedAsync(id);

        if (schedule.Status == (int)ScheduleStatus.Completed)
        {
            return true;
        }

        if (schedule.Status is not ((int)ScheduleStatus.Scheduled) and not ((int)ScheduleStatus.InProgress))
        {
            throw BusinessException.StatusInvalid("只有已排课/进行中的课程可以结束");
        }

        if (schedule.Status == (int)ScheduleStatus.Scheduled && DateTime.UtcNow < schedule.StartTime)
        {
            throw BusinessException.StatusInvalid($"课程尚未开始（{ToChinaTime(schedule.StartTime):MM-dd HH:mm}），无法结束");
        }

        var now = DateTime.UtcNow;
        var actualStart = schedule.ActualStartTime ?? now;

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            var affected = await _scheduleRepo.Updateable()
                .SetColumns(x => x.Status == (int)ScheduleStatus.Completed)
                .SetColumns(x => x.ActualStartTime == actualStart)
                .SetColumns(x => x.ActualEndTime == now)
                .SetColumns(x => x.UpdatedTime == now)
                .SetColumns(x => x.UpdatedUserId == CurrentUser.UserId)
                .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId &&
                            (x.Status == (int)ScheduleStatus.Scheduled || x.Status == (int)ScheduleStatus.InProgress))
                .ExecuteCommandAsync();

            if (affected == 0)
            {
                _sqlSugarClient.AsTenant().RollbackTran();
                return true;
            }

            // 1. 补齐未签到学生的考勤行
            var studentIds = await _scheduleStudentRepo.AsQueryable()
                .Where(x => x.ScheduleId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.StudentId)
                .ToListAsync();

            foreach (var studentId in studentIds)
            {
                await EnsureAttendanceRowAsync(id, studentId);
            }

            if (input.MarkAbsent)
            {
                await _attendanceRepo.Updateable()
                    .SetColumns(x => x.Status == (int)AttendanceStatus.Absent)
                    .Where(x => x.ScheduleId == id && x.Status == (int)AttendanceStatus.NotSigned &&
                                x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                    .ExecuteCommandAsync();
            }

            // 2. 出席学生：扣课时 + 写流水（doc 40，同一事务）
            var present = await _attendanceRepo.AsQueryable()
                .Where(x => x.ScheduleId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                            (x.Status == (int)AttendanceStatus.Present || x.Status == (int)AttendanceStatus.Late))
                .Select(x => x.StudentId)
                .ToListAsync();

            foreach (var studentId in present)
            {
                await DeductHoursAsync(studentId, schedule, now);
            }
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        // 3. 提醒老师补充学习档案
        await _messageWriter.SendAsync(
            CurrentUser.TenantId,
            CurrentUser.UserId,
            MessageType.Study,
            "请补充本节课的学习记录",
            $"{ToChinaTime(schedule.StartTime):yyyy-MM-dd HH:mm} 的课程已结束，记得填写课堂表现与学习记录",
            RelatedType.Schedule,
            id);

        // 4. 推给本节课所有家长：课程已结束（老师随后可逐个学生写反馈评语与打分）
        await NotifyParentsOfScheduleAsync(
            schedule,
            "课程已结束",
            $"「{await GetCourseNameAsync(schedule.CourseId)}」已结束上课");
            return true;
    }

    private async Task DeductHoursAsync(long studentId, Schedule schedule, DateTime now)
    {
        await using var accountLock = await _lock.LockAsync(
            $"lock:course_account:{CurrentUser.TenantId}:{studentId}:{schedule.CourseId}",
            TimeSpan.FromSeconds(10));
        if (!accountLock.Acquired)
        {
            throw BusinessException.StatusInvalid("该学员课时账户正在变更中，请稍后重试");
        }

        var account = await _studentCourseAccountRepo.AsQueryable()
            .Where(x => x.StudentId == studentId && x.CourseId == schedule.CourseId &&
                        x.TenantId == CurrentUser.TenantId && x.Status == (int)CommonStatus.Enabled && x.IsDeleted == false)
            .OrderBy(x => x.Id)
            .FirstAsync();

        if (account is null || account.RemainingHours <= 0)
        {
            return;
        }

        var alreadyDeducted = await _courseTransactionRepo.AsQueryable()
            .AnyAsync(x => x.AccountId == account.Id && x.TenantId == CurrentUser.TenantId &&
                           x.RelatedScheduleId == schedule.Id &&
                           x.TransactionType == (int)CourseTransactionType.Consumption);
        if (alreadyDeducted)
        {
            return;
        }

        // 业务规则：1 课时 = 1 节课（不按分钟/小时折算）
        var hoursToUse = Math.Min(1m, account.RemainingHours);

        if (hoursToUse <= 0)
        {
            return;
        }

        account.UsedHours += hoursToUse;
        account.RemainingHours -= hoursToUse;
        account.UpdatedTime = now;
        account.UpdatedUserId = CurrentUser.UserId;
        await _studentCourseAccountRepo.Updateable(account)
            .UpdateColumns(x => new { x.UsedHours, x.RemainingHours, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        var transaction = new CourseTransaction
        {
            AccountId = account.Id,
            TenantId = CurrentUser.TenantId,
            TransactionType = (int)CourseTransactionType.Consumption,
            Hours = -hoursToUse,
            RelatedScheduleId = schedule.Id,
            BalanceAfter = account.RemainingHours,
            Remark = "课堂完成自动扣减课时",
            OperatorId = CurrentUser.UserId,
            CreatedTime = now
        };
        await _courseTransactionRepo.Insertable(transaction).ExecuteCommandAsync();
    }

    [Route("/api/schedules/rules")]
    [HttpGet]
    public async Task<List<ScheduleRuleDto>> GetRulesAsync()
    {
        await EnsureRuleTeacherAsync();

        var stmt = _scheduleRuleRepo.AsQueryable()
            .InnerJoin<Course>((r, c) => r.CourseId == c.Id)
            .Where((r, c) => r.TenantId == CurrentUser.TenantId && r.IsDeleted == false);

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsAdmin && CurrentUser.GetTeacherId().HasValue)
        {
            var teacherId = CurrentUser.GetTeacherId()!.Value;
            stmt = stmt.Where((r, c) => r.TeacherId == teacherId);
        }

        return await stmt
            .OrderByDescending((r, c) => r.CreatedTime)
            .Select((r, c) => new ScheduleRuleDto
            {
                Id = r.Id,
                CourseId = r.CourseId,
                CourseName = c.CourseName,
                StartDate = r.StartDate,
                EndDate = r.EndDate,
                // 必须取真实列 WeekdaysJson；DTO 上的 Weekdays 是 IsIgnore 的换算属性
                WeekdaysJson = r.WeekdaysJson,
                StartTime = r.StartTime,
                EndTime = r.EndTime,
                Location = r.Location,
                RepeatType = r.RepeatType,
                Status = r.Status,
                Remark = r.Remark
            })
            .ToListAsync();
    }

    [Route("/api/schedules/rules")]
    [HttpPost]
    [OperationLog("ScheduleRule", "Save")]
    public async Task<long> SaveRuleAsync([FromBody] ScheduleRuleInput input)
    {
        var teacherId = await EnsureRuleTeacherAsync();
        var course = await EnsureCourseAccessibleAsync(input.CourseId);

        if (input.StartDate > input.EndDate)
        {
            throw BusinessException.Param("规则结束日期不能早于开始日期");
        }

        if (input.EndDate - input.StartDate > TimeSpan.FromDays(365))
        {
            throw BusinessException.Param("单次规则周期不能超过一年");
        }

        ScheduleRule rule;
        if (input.Id > 0)
        {
            rule = await _scheduleRuleRepo.AsQueryable()
                .Where(x => x.Id == input.Id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .FirstAsync() ?? throw BusinessException.NotFound("规则不存在");

            if (!CurrentUser.IsAdmin && rule.TeacherId != teacherId)
            {
                throw BusinessException.Forbidden("无权修改该规则");
            }

            rule.CourseId = input.CourseId;
            rule.StartDate = input.StartDate;
            rule.EndDate = input.EndDate;
            rule.Weekdays = input.Weekdays;
            rule.StartTime = input.StartTime;
            rule.EndTime = input.EndTime;
            rule.Location = input.Location;
            rule.RepeatType = input.RepeatType;
            rule.Status = input.Status;
            rule.Remark = input.Remark;
            CurrentUser.FillUpdate(rule, CurrentUser.UserId);

            await _scheduleRuleRepo.Updateable(rule).ExecuteCommandAsync();
            return rule.Id;
        }

        if (teacherId <= 0)
        {
            teacherId = course.TeacherId;
        }

        rule = new ScheduleRule
        {
            TeacherId = teacherId,
            CourseId = input.CourseId,
            StartDate = input.StartDate,
            EndDate = input.EndDate,
            Weekdays = input.Weekdays,
            StartTime = input.StartTime,
            EndTime = input.EndTime,
            Location = input.Location,
            RepeatType = input.RepeatType,
            Status = input.Status,
            Remark = input.Remark
        };
        CurrentUser.FillCreate(rule, CurrentUser.TenantId, CurrentUser.UserId);

        rule.Id = await _scheduleRuleRepo.Insertable(rule).ExecuteReturnBigIdentityAsync();

        // 立即生成未来 60 天实例（doc 11.2）
        await GenerateFromRulesAsync(60);

        return rule.Id;
    }

    [Route("/api/schedules/rules/{id:long}")]
    [HttpDelete]
    [OperationLog("ScheduleRule", "Delete")]
    public async Task<bool> DeleteRuleAsync(long id)
    {
        var teacherId = await EnsureRuleTeacherAsync();

        var rule = await _scheduleRuleRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("规则不存在");

        if (!CurrentUser.IsAdmin && rule.TeacherId != teacherId)
        {
            throw BusinessException.Forbidden("无权删除该规则");
        }

        rule.IsDeleted = true;
        rule.Status = (int)CommonStatus.Disabled;
        CurrentUser.FillUpdate(rule, CurrentUser.UserId);

        await _scheduleRuleRepo.Updateable(rule)
            .UpdateColumns(x => new { x.IsDeleted, x.Status, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        // 未开始的未来实例一并取消（已发生的历史课程保留）
        var now = DateTime.UtcNow;
        await _scheduleRepo.Updateable()
            .SetColumns(x => x.Status == (int)ScheduleStatus.Cancelled)
            .SetColumns(x => x.UpdatedTime == now)
            .Where(x => x.RuleId == id && x.TenantId == CurrentUser.TenantId &&
                        x.StartTime > now && x.Status == (int)ScheduleStatus.Scheduled)
            .ExecuteCommandAsync();
            return true;
    }

    private Task<long> EnsureRuleTeacherAsync()
    {
        CurrentUser.RequireAdminOrTeacher();
        if (CurrentUser.IsAdmin)
        {
            return Task.FromResult(CurrentUser.GetTeacherId() ?? 0L);
        }
        return Task.FromResult(CurrentUser.RequireTeacherId());
    }

    private async Task<Course> EnsureCourseAccessibleAsync(long courseId)
    {
        var course = await _courseRepo.AsQueryable()
            .Where(x => x.Id == courseId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("课程不存在或不属于当前机构");

        if (!CurrentUser.IsAdmin)
        {
            var teacherId = CurrentUser.RequireTeacherId();
            var isOwner = course.TeacherId == teacherId || await _sqlSugarClient.Queryable<CourseTeacher>()
                .AnyAsync(ct => ct.CourseId == courseId &&
                                ct.TeacherId == teacherId &&
                                ct.TenantId == CurrentUser.TenantId &&
                                ct.IsDeleted == false);
            if (!isOwner)
            {
                throw BusinessException.Forbidden("无权为他人课程排课或配置排课规则");
            }
        }

        return course;
    }

    private static List<long> ParseLongIds(string? csv, long? singleId = null)
    {
        var result = new List<long>();
        if (singleId.HasValue && singleId.Value > 0)
        {
            result.Add(singleId.Value);
        }
        if (!string.IsNullOrWhiteSpace(csv))
        {
            foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (long.TryParse(part, out var id) && id > 0 && !result.Contains(id))
                {
                    result.Add(id);
                }
            }
        }
        return result;
    }
}
