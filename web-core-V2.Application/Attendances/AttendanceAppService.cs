using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using SqlSugar;
using web_core_V2.Application.Attendances.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Redis;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Infrastructure.WeChat;

namespace web_core_V2.Application.Attendances;

/// <summary>考勤与二维码签到服务（doc 23 / doc 25）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class AttendanceAppService : IAttendanceAppService, IDynamicApiController, IScoped
{
    private readonly IRealtimeNotificationService _realtime;
    private readonly IEventOutboxWriter _outbox;
    private readonly IConfiguration? _configuration;
    private readonly IMessageWriter? _messageWriter;

    private readonly ISqlSugarClient _sqlSugarClient;
    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<AttendanceLog> _attendanceLogRepo;
    private readonly IRepository<Course> _courseRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo;

    private readonly IDataScopeService _dataScope;

    private readonly IServiceProvider _serviceProvider;
    private readonly IDistributedLockService? _lock;

    public AttendanceAppService(
        IServiceProvider serviceProvider,
        IDataScopeService dataScope,
        ISqlSugarClient sqlSugarClient,
        IRepository<Attendance> attendanceRepo,
        IRepository<AttendanceLog> attendanceLogRepo,
        IRepository<Course> courseRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Student> studentRepo,
        IRealtimeNotificationService? realtime = null,
        IEventOutboxWriter? outbox = null,
        IConfiguration? configuration = null,
        IMessageWriter? messageWriter = null,
        IDistributedLockService? distributedLock = null)
    {
        _serviceProvider = serviceProvider;
        _dataScope = dataScope;
        _sqlSugarClient = sqlSugarClient;
        _attendanceRepo = attendanceRepo;
        _attendanceLogRepo = attendanceLogRepo;
        _courseRepo = courseRepo;
        _scheduleRepo = scheduleRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _studentRepo = studentRepo;

        _realtime = realtime ?? new NullRealtimeNotificationService();
        _outbox = outbox ?? new NullEventOutboxWriter();
        _configuration = configuration;
        _messageWriter = messageWriter;
        _lock = distributedLock;
    }

    /// <summary>课程签到名单（doc 30.4）</summary>
    [Route("/api/attendance/schedule/{scheduleId:long}")]
    [HttpGet]
    public async Task<List<AttendanceDto>> GetByScheduleAsync(long scheduleId)
    {
        var schedule = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == scheduleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("课程不存在");

        HashSet<long>? allowedStudentIds = null;
        if (!CurrentUser.IsAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
            {
                if (!await IsTeacherOfScheduleAsync(schedule))
                {
                    throw BusinessException.Forbidden("无权查看该课次签到名单");
                }
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                allowedStudentIds = childIds.ToHashSet();
                if (allowedStudentIds.Count == 0)
                {
                    return [];
                }
            }
            else
            {
                var selfId = await _dataScope.RequireStudentIdAsync();
                allowedStudentIds = [selfId];
            }
        }

        var query = _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Student>((ss, s) => ss.StudentId == s.Id && s.IsDeleted == false)
            .LeftJoin<Attendance>((ss, s, a) => a.ScheduleId == ss.ScheduleId && a.StudentId == ss.StudentId && a.IsDeleted == false)
            .Where((ss, s, a) => ss.ScheduleId == scheduleId && ss.TenantId == CurrentUser.TenantId && ss.IsDeleted == false);

        if (allowedStudentIds is not null)
        {
            var idList = allowedStudentIds.ToList();
            query = query.Where((ss, s, a) => idList.Contains(ss.StudentId));
        }

        var rows = await query
            .OrderBy((ss, s, a) => s.RealName)
            .Select((ss, s, a) => new AttendanceDto
            {
                Id = a.Id,
                ScheduleId = ss.ScheduleId,
                StudentId = s.Id,
                StudentName = s.RealName,
                Status = a.Status,
                SignInTime = a.SignInTime,
                SignOutTime = a.SignOutTime,
                SignInType = a.SignInType,
                Remark = a.Remark
            })
            .ToListAsync();

        // 尚未生成考勤记录的学生，按“未签到”返回
        foreach (var row in rows.Where(x => x.Id == 0))
        {
            row.Status = (int)AttendanceStatus.NotSigned;
        }

        return rows;
    }

    /// <summary>
    /// 签到：同一 ScheduleId + StudentId 必须幂等（doc 25 / doc 39.6）
    /// </summary>
    [Route("/api/attendance/sign-in")]
    [HttpPost]
    [OperationLog("Attendance", "SignIn")]
    public async Task<AttendanceDto> SignInAsync([FromBody] SignInInput input)
    {
        var now = DateTime.UtcNow;
        var isParentQrSign = CurrentUser.IsInRole(AppConstants.Role.Parent) &&
                             !IsTeacherOrAdmin() &&
                             input.SignInType == (int)SignInType.ParentQrCode;
        var studentId = await ResolveStudentIdAsync(input.StudentId, allowParentQr: isParentQrSign);
        var schedule = await GetScheduleAsync(input.ScheduleId);

        // 学生/家长扫码签到受时间窗限制；老师/管理员手动点名/补签豁免时间窗
        var isProxySignIn = IsTeacherOrAdmin();
        if (isProxySignIn && CurrentUser.IsInRole(AppConstants.Role.Teacher) &&
            !CurrentUser.IsAdmin &&
            !await IsTeacherOfScheduleAsync(schedule))
        {
            throw BusinessException.Forbidden("只能为自己名下的课程代签");
        }

        EnsureScheduleSignable(schedule, now, isProxySignIn);

        var existing = await GetAttendanceAsync(input.ScheduleId, studentId);
        if (existing is not null && existing.Status != (int)AttendanceStatus.NotSigned)
        {
            // 幂等：已完成签到重复点击只返回同一条记录
            return await ToDtoAsync(existing, studentId);
        }

        var scheduleStudent = await _scheduleStudentRepo.AsQueryable()
            .Where(x => x.ScheduleId == input.ScheduleId && x.StudentId == studentId &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        if (scheduleStudent is null || scheduleStudent.Status == (int)ScheduleStudentStatus.Removed)
        {
            throw BusinessException.Forbidden("该学生不在本节课的学生名单中");
        }

        // 学生/家长扫码禁止客户端自填 Status 与 SignInTime，仅老师/管理员代签可指定
        var signInTime = isProxySignIn && input.SignInTime.HasValue
            ? NormalizeUtc(input.SignInTime.Value)
            : now;
        int status = isProxySignIn ? input.Status : (int)AttendanceStatus.Present;
        if (scheduleStudent?.Status == (int)ScheduleStudentStatus.Leave)
        {
            status = (int)AttendanceStatus.Leave;
        }
        else if (signInTime > schedule.EndTime && status == (int)AttendanceStatus.Present)
        {
            status = (int)AttendanceStatus.Late;
        }

        // 按操作者真实身份确定签到来源：老师/管理员=老师签到，家长扫码=家长扫码，学生=学生扫码/自助
        var resolvedSignInType = isProxySignIn
            ? (int)SignInType.Manual
            : (isParentQrSign
                ? (int)SignInType.ParentQrCode
                : (input.SignInType == (int)SignInType.Self ? (int)SignInType.Self : (int)SignInType.QrCode));

        var attendance = existing ?? new Attendance
        {
            ScheduleId = input.ScheduleId,
            StudentId = studentId
        };
        attendance.Status = status;
        attendance.SignInTime = signInTime;
        attendance.SignInType = resolvedSignInType;
        attendance.Remark = input.Remark;
        attendance.OperatorId = CurrentUser.UserId;
        if (existing is null)
        {
            CurrentUser.FillCreate(attendance, CurrentUser.TenantId, CurrentUser.UserId);
        }
        else
        {
            CurrentUser.FillUpdate(attendance, CurrentUser.UserId);
        }

        try
        {
            _sqlSugarClient.AsTenant().BeginTran();
            try
            {
                if (existing is null)
                {
                    attendance.Id = await _attendanceRepo.Insertable(attendance).ExecuteReturnBigIdentityAsync();
                }
                else
                {
                    await _attendanceRepo.Updateable(attendance)
                        .UpdateColumns(x => new { x.Status, x.SignInTime, x.SignInType, x.Remark, x.OperatorId, x.UpdatedTime, x.UpdatedUserId })
                        .ExecuteCommandAsync();
                }
                await WriteLogAsync(attendance.Id, existing?.Status, status, existing?.SignInTime, signInTime, input.Remark, CurrentUser.UserId);

                // 事务内写发件箱，保证事件不丢（doc 11）
                await _outbox.WriteAsync(await BuildAttendanceEvent(schedule, studentId, status, signInTime, isNew: existing is null, signInType: resolvedSignInType), "Schedule");
                _sqlSugarClient.AsTenant().CommitTran();
            }
            catch
            {
                _sqlSugarClient.AsTenant().RollbackTran();
                throw;
            }
        }
        catch
        {
            var duplicated = await GetAttendanceAsync(input.ScheduleId, studentId);
            if (duplicated is not null)
            {
                return await ToDtoAsync(duplicated, studentId);
            }

            throw;
        }

        // 事务提交后再推送实时事件
        await PublishAsync(await BuildAttendanceEvent(schedule, studentId, status, signInTime, isNew: existing is null, signInType: resolvedSignInType));

        // 推给该学生的所有家长（签到/代签都会通知，家长端消息中心可见）
        if (_messageWriter is not null)
        {
            var studentName = await _studentRepo.AsQueryable()
                .Where(x => x.Id == studentId)
                .Select(x => x.RealName)
                .FirstAsync() ?? "孩子";

            var courseName = await _courseRepo.AsQueryable()
                .Where(x => x.Id == schedule.CourseId)
                .Select(x => x.CourseName)
                .FirstAsync() ?? "课程";

            var statusText = (AttendanceStatus)status switch
            {
                AttendanceStatus.Present => "已签到",
                AttendanceStatus.Late => "迟到",
                AttendanceStatus.Leave => "请假",
                AttendanceStatus.Absent => "缺勤",
                _ => "已签到"
            };

            await _messageWriter.SendToParentsOfStudentsAsync(
                CurrentUser.TenantId,
                [studentId],
                MessageType.Attendance,
                $"{studentName} 已签到",
                $"「{courseName}」{ToChinaTime(schedule.StartTime):MM-dd HH:mm} {statusText}",
                RelatedType.Schedule,
                schedule.Id);

            // 微信订阅消息：签到结果（家长 + 学生）
            var stuUserId = await _studentRepo.AsQueryable()
                .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
                .Select(x => x.UserId)
                .FirstAsync();
            var signWxData = new Dictionary<string, object>
            {
                ["thing6"] = WeChatTemplateValue.Thing(courseName, "课程签到"),
                ["thing49"] = WeChatTemplateValue.Thing(studentName, "学员"),
                ["phrase1"] = WeChatTemplateValue.Phrase(statusText, "已签到"),
                ["time52"] = WeChatTemplateValue.Time(ToChinaTime(schedule.StartTime)),
                ["thing20"] = WeChatTemplateValue.Thing(schedule.Location, "课堂考勤已更新")
            };
            var signPage = $"pages/lesson-detail/lesson-detail?id={schedule.Id}";
            await _messageWriter.SendWeChatSubscribeToParentsAsync(
                CurrentUser.TenantId,
                [studentId],
                AppConstants.TemplateCode.AttendanceResult,
                signWxData,
                page: signPage);
            if (stuUserId is > 0)
            {
                await _messageWriter.SendWeChatSubscribeAsync(
                    CurrentUser.TenantId,
                    [stuUserId.Value],
                    AppConstants.TemplateCode.AttendanceResult,
                    signWxData,
                    page: signPage);
            }
        }

        return await ToDtoAsync(attendance, studentId);
    }

    [Route("/api/attendance/sign-out")]
    [HttpPost]
    [OperationLog("Attendance", "SignOut")]
    public async Task<AttendanceDto> SignOutAsync([FromBody] SignOutInput input)
    {
        var now = DateTime.UtcNow;
        var studentId = await ResolveStudentIdAsync(input.StudentId);
        var schedule = await GetScheduleAsync(input.ScheduleId);

        if (IsTeacherOrAdmin() && CurrentUser.IsInRole(AppConstants.Role.Teacher) &&
            !CurrentUser.IsAdmin &&
            !await IsTeacherOfScheduleAsync(schedule))
        {
            throw BusinessException.Forbidden("只能为自己名下的课程签退");
        }

        var attendance = await GetAttendanceAsync(input.ScheduleId, studentId)
            ?? throw BusinessException.NotFound("尚未签到，无法签退");

        attendance.SignOutTime = now;
        attendance.UpdatedTime = now;
        attendance.UpdatedUserId = CurrentUser.UserId;

        await _attendanceRepo.Updateable(attendance)
            .UpdateColumns(x => new { x.SignOutTime, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        return await ToDtoAsync(attendance, studentId);
    }

    private static DateTime NormalizeUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
    };

    private static DateTime ToChinaTime(DateTime dt)
        => (dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc)).AddHours(8);

    private static bool IsBillableStatus(int status)
        => status == (int)AttendanceStatus.Present || status == (int)AttendanceStatus.Late;

    /// <summary>修改考勤（含变更留痕，doc 7.23）</summary>
    [Route("/api/attendance/{id:long}")]
    [HttpPut]
    [OperationLog("Attendance", "Update")]
    public async Task<AttendanceDto> UpdateAsync(long id, [FromBody] UpdateAttendanceInput input)
    {
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师或管理员可修改考勤记录");
        }

        var attendance = await _attendanceRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("考勤记录不存在");

        var schedule = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == attendance.ScheduleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        if (schedule is not null && CurrentUser.IsInRole(AppConstants.Role.Teacher) &&
            !CurrentUser.IsAdmin &&
            !await IsTeacherOfScheduleAsync(schedule))
        {
            throw BusinessException.Forbidden("只能修改自己名下课程的考勤记录");
        }

        var oldStatus = attendance.Status;
        var oldTime = attendance.SignInTime;
        var now = DateTime.UtcNow;

        attendance.Status = input.Status;
        attendance.Remark = input.Remark;
        attendance.OperatorId = CurrentUser.UserId;
        // 老师手动改为已到课/迟到时，支持写入自定义签到时间并补齐来源
        if (input.Status == (int)AttendanceStatus.Present || input.Status == (int)AttendanceStatus.Late)
        {
            if (input.SignInTime.HasValue)
            {
                attendance.SignInTime = NormalizeUtc(input.SignInTime.Value);
            }
            else if (oldStatus == (int)AttendanceStatus.NotSigned)
            {
                attendance.SignInTime ??= now;
            }

            if (oldStatus == (int)AttendanceStatus.NotSigned ||
                !IsBillableStatus(oldStatus) ||
                attendance.SignInType == 0)
            {
                attendance.SignInTime ??= now;
                attendance.SignInType = (int)SignInType.Manual;
            }
        }
        CurrentUser.FillUpdate(attendance, CurrentUser.UserId);

        IDistributedLockHandle? accountLock = null;
        if (schedule is not null && schedule.Status == (int)ScheduleStatus.Completed &&
            IsBillableStatus(oldStatus) != IsBillableStatus(input.Status) &&
            _lock is not null)
        {
            accountLock = await _lock.LockAsync(
                $"lock:course_account:{CurrentUser.TenantId}:{attendance.StudentId}:{schedule.CourseId}",
                TimeSpan.FromSeconds(10));
            if (!accountLock.Acquired)
            {
                throw BusinessException.StatusInvalid("该学员课时账户正在变更中，请稍后重试");
            }
        }

        try
        {
            _sqlSugarClient.AsTenant().BeginTran();
            try
            {
                await _attendanceRepo.Updateable(attendance)
                    .UpdateColumns(x => new { x.Status, x.SignInTime, x.SignInType, x.Remark, x.OperatorId, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();

                await WriteLogAsync(attendance.Id, oldStatus, input.Status, oldTime, attendance.SignInTime, input.Reason, CurrentUser.UserId);

                if (schedule is not null && schedule.Status == (int)ScheduleStatus.Completed &&
                    IsBillableStatus(oldStatus) != IsBillableStatus(input.Status))
                {
                    await ReconcileHoursAfterAttendanceChangeAsync(attendance.StudentId, schedule, IsBillableStatus(input.Status), now);
                }

                _sqlSugarClient.AsTenant().CommitTran();
            }
            catch
            {
                _sqlSugarClient.AsTenant().RollbackTran();
                throw;
            }
        }
        finally
        {
            if (accountLock is not null)
            {
                await accountLock.DisposeAsync();
            }
        }

        if (schedule is not null)
        {
            var evt = RealtimeEvent.Create(
                CurrentUser.TenantId,
                RealtimeEventTypes.AttendanceUpdated,
                "Schedule",
                schedule.Id,
                new
                {
                    attendanceId = attendance.Id,
                    studentId = attendance.StudentId,
                    studentName = await GetStudentNameAsync(attendance.StudentId),
                    oldStatus,
                    newStatus = input.Status,
                    reason = input.Reason
                });

            evt.Routing.Tenant = true;
            evt.Routing.ScheduleId = schedule.Id;
            evt.Routing.TeacherIds.Add(schedule.TeacherId);

            await PublishAsync(evt);
        }

        return await ToDtoAsync(attendance, attendance.StudentId);
    }

    [Route("/api/attendance/statistics")]
    [HttpGet]
    public async Task<List<AttendanceStatisticsDto>> GetStatisticsAsync([FromQuery] long? studentId, [FromQuery] DateTime? from, [FromQuery] DateTime? to)
    {
        var stmt = _attendanceRepo.AsQueryable()
            .InnerJoin<Student>((a, s) => a.StudentId == s.Id && s.IsDeleted == false)
            .Where((a, s) => a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
            .WhereIF(studentId.HasValue, (a, s) => a.StudentId == studentId!.Value)
            .WhereIF(from.HasValue, (a, s) => a.CreatedTime >= from!.Value)
            .WhereIF(to.HasValue, (a, s) => a.CreatedTime < to!.Value);

        if (!CurrentUser.IsAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
            {
                var teacherId = CurrentUser.RequireTeacherId();
                var tid = CurrentUser.TenantId;
                var coCourseIds = await _sqlSugarClient.Queryable<CourseTeacher>()
                    .Where(ct => ct.TenantId == tid && ct.TeacherId == teacherId && ct.IsDeleted == false)
                    .Select(ct => ct.CourseId)
                    .Distinct()
                    .ToListAsync();

                stmt = stmt.Where((a, s) => SqlFunc.Subqueryable<Schedule>()
                    .Where(sc => sc.Id == a.ScheduleId && sc.TenantId == tid && sc.IsDeleted == false &&
                                 (sc.TeacherId == teacherId || coCourseIds.Contains(sc.CourseId)))
                    .Any());
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                if (childIds.Count == 0)
                {
                    return [];
                }
                stmt = stmt.Where((a, s) => childIds.Contains(a.StudentId));
            }
            else
            {
                var selfId = await _dataScope.RequireStudentIdAsync();
                stmt = stmt.Where((a, s) => a.StudentId == selfId);
            }
        }

        return await stmt
            .GroupBy((a, s) => new { a.StudentId, s.RealName })
            .Select((a, s) => new AttendanceStatisticsDto
            {
                StudentId = a.StudentId,
                StudentName = s.RealName,
                TotalCount = SqlFunc.AggregateCount(a.Id),
                PresentCount = SqlFunc.AggregateSum(SqlFunc.IIF(a.Status == (int)AttendanceStatus.Present, 1, 0)),
                LateCount = SqlFunc.AggregateSum(SqlFunc.IIF(a.Status == (int)AttendanceStatus.Late, 1, 0)),
                LeaveCount = SqlFunc.AggregateSum(SqlFunc.IIF(a.Status == (int)AttendanceStatus.Leave, 1, 0)),
                AbsentCount = SqlFunc.AggregateSum(SqlFunc.IIF(a.Status == (int)AttendanceStatus.Absent, 1, 0))
            })
            .ToListAsync();
    }

    private async Task<long> ResolveStudentIdAsync(long? inputStudentId, bool allowParentQr = false)
    {
        if (CurrentUser.IsInRole(AppConstants.Role.Parent) && !IsTeacherOrAdmin())
        {
            if (!allowParentQr)
            {
                throw BusinessException.Forbidden("家长请通过扫描课堂二维码为孩子签到");
            }

            var childIds = await _dataScope.GetMyChildIdsAsync();
            if (!inputStudentId.HasValue || !childIds.Contains(inputStudentId.Value))
            {
                throw BusinessException.Forbidden("只能为自己绑定的孩子扫码签到");
            }

            return inputStudentId.Value;
        }

        if (inputStudentId.HasValue)
        {
            if (!IsTeacherOrAdmin())
            {
                var selfId = await _dataScope.RequireStudentIdAsync();
                if (selfId != inputStudentId.Value)
                {
                    throw BusinessException.Forbidden("不能代他人签到");
                }
                return selfId;
            }

            return inputStudentId.Value;
        }

        return await _dataScope.RequireStudentIdAsync();
    }

    private void EnsureNotParent()
    {
        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            throw BusinessException.Forbidden("家长账号不可执行该操作");
        }
    }

    private async Task ReconcileHoursAfterAttendanceChangeAsync(long studentId, Schedule schedule, bool nowBillable, DateTime now)
    {
        var account = await _sqlSugarClient.Queryable<StudentCourseAccount>()
            .Where(x => x.StudentId == studentId && x.CourseId == schedule.CourseId &&
                        x.TenantId == CurrentUser.TenantId && x.Status == (int)CommonStatus.Enabled && x.IsDeleted == false)
            .OrderBy(x => x.Id)
            .FirstAsync();

        if (account is null)
        {
            return;
        }

        // 计算该课次在该账户下的净已扣课时（Consumption 为负、Refund 为正，因此 netConsumed = -Sum(Hours)）
        var txRows = await _sqlSugarClient.Queryable<CourseTransaction>()
            .Where(x => x.AccountId == account.Id && x.TenantId == CurrentUser.TenantId &&
                        x.RelatedScheduleId == schedule.Id &&
                        (x.TransactionType == (int)CourseTransactionType.Consumption ||
                         x.TransactionType == (int)CourseTransactionType.Refund))
            .Select(x => x.Hours)
            .ToListAsync();
        var netConsumed = Math.Max(0m, -txRows.Sum());

        if (nowBillable)
        {
            // 本课次已有净扣减则幂等跳过，避免重复补扣
            if (netConsumed > 0m || account.RemainingHours <= 0m)
            {
                return;
            }

            // 业务规则：1 课时 = 1 节课（不按分钟/小时折算）
            var hoursToUse = Math.Min(1m, account.RemainingHours);
            if (hoursToUse <= 0m)
            {
                return;
            }

            account.UsedHours += hoursToUse;
            account.RemainingHours -= hoursToUse;
            account.UpdatedTime = now;
            account.UpdatedUserId = CurrentUser.UserId;
            await _sqlSugarClient.Updateable(account)
                .UpdateColumns(x => new { x.UsedHours, x.RemainingHours, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();

            await _sqlSugarClient.Insertable(new CourseTransaction
            {
                AccountId = account.Id,
                TenantId = CurrentUser.TenantId,
                TransactionType = (int)CourseTransactionType.Consumption,
                Hours = -hoursToUse,
                RelatedScheduleId = schedule.Id,
                BalanceAfter = account.RemainingHours,
                Remark = "课后考勤修正补扣课时",
                OperatorId = CurrentUser.UserId,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }
        else
        {
            // 仅退还本课次实际净扣减额（netConsumed <= 0 说明未扣或已退还，幂等跳过，彻底杜绝无限刷课时）
            if (netConsumed <= 0m)
            {
                return;
            }

            var hoursToRefund = netConsumed;
            account.UsedHours = Math.Max(0m, account.UsedHours - hoursToRefund);
            account.RemainingHours += hoursToRefund;
            account.UpdatedTime = now;
            account.UpdatedUserId = CurrentUser.UserId;
            await _sqlSugarClient.Updateable(account)
                .UpdateColumns(x => new { x.UsedHours, x.RemainingHours, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();

            await _sqlSugarClient.Insertable(new CourseTransaction
            {
                AccountId = account.Id,
                TenantId = CurrentUser.TenantId,
                TransactionType = (int)CourseTransactionType.Refund,
                Hours = hoursToRefund,
                RelatedScheduleId = schedule.Id,
                BalanceAfter = account.RemainingHours,
                Remark = "课后考勤修正退还课时",
                OperatorId = CurrentUser.UserId,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }
    }

    private async Task<bool> IsTeacherOfScheduleAsync(Schedule schedule)
    {
        var teacherId = CurrentUser.GetTeacherId();
        if (!teacherId.HasValue)
        {
            return false;
        }
        if (schedule.TeacherId == teacherId.Value)
        {
            return true;
        }
        return await _sqlSugarClient.Queryable<CourseTeacher>()
            .AnyAsync(ct => ct.CourseId == schedule.CourseId &&
                            ct.TeacherId == teacherId.Value &&
                            ct.TenantId == CurrentUser.TenantId &&
                            ct.IsDeleted == false);
    }

    /// <summary>「代签」主体白名单：仅老师与管理员（家长由 EnsureNotParent 拦掉）</summary>
    private bool IsTeacherOrAdmin() => CurrentUser.IsAdminOrTeacher;

    private async Task<Schedule> GetScheduleAsync(long scheduleId)
    {
        return await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == scheduleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("课程不存在");
    }

    /// <summary>
    /// 签到窗口校验（doc 7.4：可配置提前/最晚签到时间）
    /// </summary>
    /// <summary>
    /// 签到时间窗校验。
    /// <paramref name="isProxySignIn"/> = true 表示老师/管理员代签：只校验排课状态，
    /// 不受课前/课后时间窗限制（课后补签、以及没有微信号/手机的学生都必须能签上）。
    /// 时间窗可通过配置调整：Attendance:SignInBeforeMinutes / Attendance:SignInAfterMinutes（默认 15/15）。
    /// </summary>
    private void EnsureScheduleSignable(Schedule schedule, DateTime now, bool isProxySignIn = false)
    {
        if (schedule.Status is (int)ScheduleStatus.Cancelled or (int)ScheduleStatus.Rescheduled)
        {
            throw BusinessException.StatusInvalid("已取消/已调课的排课不能签到");
        }

        // 「开始上课」闸门（doc 30.4）：对**所有**签到生效——老师点「开始上课」后课次进入
        // 进行中，学生扫码/自助签到与老师代签都要求进行中；未开始上课不允许签到。
        // 代签（老师/管理员）仍豁免「课前/课后时间窗」，保证课中补签可用。
        if (schedule.Status != (int)ScheduleStatus.InProgress)
        {
            throw BusinessException.StatusInvalid(
                schedule.Status == (int)ScheduleStatus.Scheduled
                    ? "老师尚未开始上课，开始后才能签到"
                    : "本节课已结束，无法签到");
        }

        if (isProxySignIn)
        {
            return;
        }

        var beforeMinutes = _configuration?.GetValue<int?>("Attendance:SignInBeforeMinutes") ?? 15;
        var afterMinutes = _configuration?.GetValue<int?>("Attendance:SignInAfterMinutes") ?? 15;

        if (now < schedule.StartTime.AddMinutes(-beforeMinutes))
        {
            throw BusinessException.StatusInvalid($"课程开始前 {beforeMinutes} 分钟内才可以签到");
        }

        if (now > schedule.EndTime.AddMinutes(afterMinutes))
        {
            throw BusinessException.StatusInvalid("已超过最晚签到时间，请联系老师手动补签");
        }
    }

    private async Task<Attendance?> GetAttendanceAsync(long scheduleId, long studentId) =>
        await _attendanceRepo.AsQueryable()
            .Where(x => x.ScheduleId == scheduleId && x.StudentId == studentId &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

    private Task WriteLogAsync(
        long attendanceId,
        int? oldStatus,
        int newStatus,
        DateTime? oldTime,
        DateTime? newTime,
        string? reason,
        long operatorId)
        => _attendanceLogRepo.Insertable(new AttendanceLog
        {
            TenantId = CurrentUser.TenantId,
            AttendanceId = attendanceId,
            OldStatus = oldStatus,
            NewStatus = newStatus,
            OldTime = oldTime,
            NewTime = newTime,
            Reason = reason,
            OperatorId = operatorId,
            CreatedTime = DateTime.UtcNow
        }).ExecuteCommandAsync();

    private async Task<AttendanceDto> ToDtoAsync(Attendance attendance, long studentId)
    {
        return new AttendanceDto
        {
            Id = attendance.Id,
            ScheduleId = attendance.ScheduleId,
            StudentId = attendance.StudentId,
            StudentName = await GetStudentNameAsync(studentId),
            Status = attendance.Status,
            SignInTime = attendance.SignInTime,
            SignOutTime = attendance.SignOutTime,
            SignInType = attendance.SignInType,
            Remark = attendance.Remark
        };
    }

    private async Task<string> GetStudentNameAsync(long studentId) =>
        await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId)
            .Select(x => x.RealName)
            .FirstAsync() ?? string.Empty;

    internal async Task<RealtimeEvent> BuildAttendanceEvent(
        Schedule schedule,
        long studentId,
        int status,
        DateTime signInTime,
        bool isNew,
        int signInType = (int)SignInType.Manual)
    {
        // 管理后台的「最近事件」需要可读描述：补学生名与课程名
        var studentName = await GetStudentNameAsync(studentId);
        var courseName = await _courseRepo.AsQueryable()
            .Where(x => x.Id == schedule.CourseId)
            .Select(x => x.CourseName)
            .FirstAsync() ?? string.Empty;

        var evt = RealtimeEvent.Create(
            CurrentUser.TenantId,
            RealtimeEventTypes.AttendanceSigned,
            "Schedule",
            schedule.Id,
            new
            {
                scheduleId = schedule.Id,
                courseId = schedule.CourseId,
                courseName,
                studentId,
                studentName,
                status = ((AttendanceStatus)status).ToString(),
                signInTime,
                signInType = ((SignInType)signInType).ToString(),
                signInTypeName = EnumDisplay.SignInTypeText(signInType),
                isNew
            });

        evt.Routing.Tenant = true;
        evt.Routing.ScheduleId = schedule.Id;
        evt.Routing.TeacherIds.Add(schedule.TeacherId);
        evt.Routing.StudentIds.Add(studentId);

        return evt;
    }

    internal async Task PublishAsync(RealtimeEvent evt)
    {
        try
        {
            await _realtime.PublishAsync(evt);
        }
        catch (Exception)
        {
            // doc 14：实时通道异常不得阻断业务
        }
    }
    
    [Route("/api/attendance/qrcode")]
    [HttpPost]
    [OperationLog("Attendance", "CreateQrCode")]
    public Task<QrCodeDto> CreateQrCodeAsync([FromBody] CreateQrCodeInput input)
        => _serviceProvider.GetRequiredService<QrCodeService>().CreateAsync(input);

    [Route("/api/attendance/qrcode/resolve")]
    [HttpPost]
    public Task<QrCodeResolveDto> ResolveQrCodeAsync([FromBody] QrCodeTokenInput input)
        => _serviceProvider.GetRequiredService<QrCodeService>().ResolveAsync(input.Token, input.StudentId);

    [Route("/api/attendance/qrcode/sign")]
    [HttpPost]
    [OperationLog("Attendance", "QrCodeSignIn")]
    public Task<AttendanceDto> SignByQrCodeAsync([FromBody] QrCodeTokenInput input)
        => _serviceProvider.GetRequiredService<QrCodeService>().SignAsync(input.Token, input.StudentId);

    [Route("/api/attendance/qrcode/disable")]
    [HttpPost]
    public Task<bool> DisableQrCodeAsync([FromBody] QrCodeDisableInput input)
        => _serviceProvider.GetRequiredService<QrCodeService>().DisableAsync(input.QrCodeId);

    [Route("/api/attendance/qrcode/{id:long}")]
    [HttpGet]
    public Task<QrCodeDto> GetQrCodeAsync(long id)
        => _serviceProvider.GetRequiredService<QrCodeService>().GetAsync(id);

}
