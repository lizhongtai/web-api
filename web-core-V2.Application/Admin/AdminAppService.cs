using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Admin.Dto;
using web_core_V2.Application.Schedules.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Extensions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Application.Admin;

/// <summary>管理后台 Dashboard 服务（doc 16）</summary>
[ApiDescriptionSettings("Default")]
[Authorize(Roles = $"{AppConstants.Role.SuperAdmin},{AppConstants.Role.TenantAdmin},{AppConstants.Role.Teacher}")]
public sealed class AdminAppService : IAdminAppService, IDynamicApiController, IScoped
{
    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<CourseStudent> _courseStudentRepo;
    private readonly IRepository<CourseTeacher> _courseTeacherRepo;
    private readonly IRepository<Homework> _homeworkRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo;
    private readonly IRepository<LeaveRequest> _leaveRequestRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<StudentDailySnapshot> _studentDailySnapshotRepo;
    private readonly IRepository<Teacher> _teacherRepo;

    public AdminAppService(
        IRepository<Attendance> attendanceRepo,
        IRepository<CourseStudent> courseStudentRepo,
        IRepository<CourseTeacher> courseTeacherRepo,
        IRepository<Homework> homeworkRepo,
        IRepository<HomeworkStudent> homeworkStudentRepo,
        IRepository<LeaveRequest> leaveRequestRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<Student> studentRepo,
        IRepository<StudentDailySnapshot> studentDailySnapshotRepo,
        IRepository<Teacher> teacherRepo)
    {
        _attendanceRepo = attendanceRepo;
        _courseStudentRepo = courseStudentRepo;
        _courseTeacherRepo = courseTeacherRepo;
        _homeworkRepo = homeworkRepo;
        _homeworkStudentRepo = homeworkStudentRepo;
        _leaveRequestRepo = leaveRequestRepo;
        _scheduleRepo = scheduleRepo;
        _studentRepo = studentRepo;
        _studentDailySnapshotRepo = studentDailySnapshotRepo;
        _teacherRepo = teacherRepo;

    }

    [Route("/api/admin/dashboard")]
    [HttpGet]
    public async Task<AdminDashboardDto> GetDashboardAsync()
    {
        CurrentUser.RequireAdminOrTeacher();

        // 老师可看概览（菜单目录对老师开放），但必须看「自己的」数据：
        // 此前首行 RequireAdmin() 导致普通老师必报 403，且老师分支沦为死代码。
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin)
        {
            var teacherId = CurrentUser.RequireTeacherId();
            return await BuildTeacherDashboardAsync(teacherId);
        }

        return await BuildAdminDashboardAsync();
    }

    private static DateTime GetChinaTodayUtc()
        => DateTime.SpecifyKind(DateTime.UtcNow.AddHours(8).Date.AddHours(-8), DateTimeKind.Utc);

    private long? GetScopedTeacherId()
    {
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        return isAdmin ? null : CurrentUser.GetTeacherId();
    }

    /// <summary>老师视角概览：只统计该老师名下的课次 / 签到 / 作业 / 请假 / 学员</summary>
    private async Task<AdminDashboardDto> BuildTeacherDashboardAsync(long teacherId)
    {
        var today = GetChinaTodayUtc();
        var tomorrow = today.AddDays(1);
        var weekStart = today.AddDays(-6);

        var dto = new AdminDashboardDto
        {
            TeacherCount = 1
        };

        var myTodaySchedules = await _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.TeacherId == teacherId &&
                        x.StartTime >= today && x.StartTime < tomorrow)
            .ToListAsync();

        dto.TodayCourseCount = myTodaySchedules.Count;

        dto.TodaySignInCount = await _attendanceRepo.AsQueryable()
            .InnerJoin<Schedule>((a, s) => a.ScheduleId == s.Id)
            .Where((a, s) => a.TenantId == CurrentUser.TenantId && a.IsDeleted == false &&
                              s.TeacherId == teacherId && s.IsDeleted == false &&
                              a.SignInTime >= today && a.SignInTime < tomorrow)
            .CountAsync();

        dto.PendingHomeworkCount = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false &&
                              h.TeacherId == teacherId && h.IsDeleted == false &&
                              hs.Status == (int)HomeworkStudentStatus.Submitted)
            .CountAsync();

        dto.PendingLeaveCount = await _leaveRequestRepo.AsQueryable()
            .InnerJoin<Schedule>((lr, s) => lr.ScheduleId == s.Id)
            .Where((lr, s) => lr.TenantId == CurrentUser.TenantId && lr.IsDeleted == false &&
                              s.TeacherId == teacherId && s.IsDeleted == false &&
                              lr.Status == (int)LeaveRequestStatus.Pending)
            .CountAsync();

        // 我的学员：我主讲或副讲课程的在读学生（去重）
        var myCourseIds = await _courseTeacherRepo.AsQueryable()
            .Where(ct => ct.TenantId == CurrentUser.TenantId && ct.TeacherId == teacherId && ct.IsDeleted == false)
            .Select(ct => ct.CourseId)
            .Distinct()
            .ToListAsync();

        dto.StudentCount = await _courseStudentRepo.AsQueryable()
            .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
            .Where((cs, c) => cs.TenantId == CurrentUser.TenantId && cs.IsDeleted == false &&
                              (c.TeacherId == teacherId || myCourseIds.Contains(c.Id)) &&
                              c.IsDeleted == false &&
                              cs.Status == (int)CommonStatus.Enabled)
            .Select((cs, c) => cs.StudentId)
            .Distinct()
            .CountAsync();

        // 近 7 日出勤趋势（我的课次）
        dto.AttendanceTrend = await BuildTrendAsync(weekStart, tomorrow, teacherId);

        var attendanceTotal = dto.AttendanceTrend.Sum(x => x.AttendanceCount);
        var courseTotal = dto.AttendanceTrend.Sum(x => x.CourseCount);
        dto.AttendanceRate = courseTotal == 0 ? 0 : Math.Round((decimal)attendanceTotal / courseTotal * 100, 2);

        var homework = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false &&
                              h.TeacherId == teacherId && h.IsDeleted == false &&
                              hs.CreatedTime >= weekStart)
            .ToListAsync();

        dto.HomeworkSubmitRate = homework.Count == 0
            ? 0
            : Math.Round((decimal)homework.Count(x => x.Status >= (int)HomeworkStudentStatus.Submitted) / homework.Count * 100, 2);

        dto.TodaySchedules = await _scheduleRepo.AsQueryable()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((s, c, t) => s.TeacherId == t.Id)
            .Where((s, c, t) => s.TenantId == CurrentUser.TenantId && s.TeacherId == teacherId &&
                                s.StartTime >= today && s.StartTime < tomorrow && s.IsDeleted == false)
            .OrderBy((s, c, t) => s.StartTime)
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
                SourceType = s.SourceType
            })
            .ToListAsync();

        dto.PendingLeaves = await _leaveRequestRepo.AsQueryable()
            .InnerJoin<Schedule>((lr, s) => lr.ScheduleId == s.Id)
            .InnerJoin<Student>((lr, s, st) => lr.StudentId == st.Id)
            .Where((lr, s, st) => lr.TenantId == CurrentUser.TenantId && s.TeacherId == teacherId &&
                                  s.IsDeleted == false && lr.IsDeleted == false &&
                                  lr.Status == (int)LeaveRequestStatus.Pending)
            .OrderByDescending((lr, s, st) => lr.CreatedTime)
            .Select((lr, s, st) => new LeaveRequestDto
            {
                Id = lr.Id,
                ScheduleId = lr.ScheduleId,
                ScheduleStartTime = s.StartTime,
                StudentId = lr.StudentId,
                StudentName = st.RealName,
                Reason = lr.Reason ?? string.Empty,
                Status = lr.Status,
                ApproveRemark = lr.ApproveRemark,
                CreatedTime = lr.CreatedTime
            })
            .Take(10)
            .ToListAsync();

        return dto;
    }

    /// <summary>管理员视角概览：全租户口径</summary>
    private async Task<AdminDashboardDto> BuildAdminDashboardAsync()
    {
        var today = GetChinaTodayUtc();
        var tomorrow = today.AddDays(1);
        var weekStart = today.AddDays(-6);

        var dto = new AdminDashboardDto();

        var todaySchedules = await _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Where(x => x.StartTime >= today && x.StartTime < tomorrow)
            .ToListAsync();

        dto.TodayCourseCount = todaySchedules.Count;

        dto.TodaySignInCount = await _attendanceRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Where(x => x.SignInTime >= today && x.SignInTime < tomorrow)
            .CountAsync();

        dto.PendingHomeworkCount = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
            .Where((hs, h) => hs.Status == (int)HomeworkStudentStatus.Submitted)
            .CountAsync();

        dto.PendingLeaveCount = await _leaveRequestRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                        x.Status == (int)LeaveRequestStatus.Pending)
            .CountAsync();

        dto.TeacherCount = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
            .CountAsync();

        dto.StudentCount = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
            .CountAsync();

        // 近 7 日出勤趋势
        dto.AttendanceTrend = await BuildTrendAsync(weekStart, tomorrow);

        var attendanceTotal = dto.AttendanceTrend.Sum(x => x.AttendanceCount);
        var courseTotal = dto.AttendanceTrend.Sum(x => x.CourseCount);
        dto.AttendanceRate = courseTotal == 0 ? 0 : Math.Round((decimal)attendanceTotal / courseTotal * 100, 2);

        var homework = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Where(x => x.CreatedTime >= weekStart)
            .ToListAsync();

        dto.HomeworkSubmitRate = homework.Count == 0
            ? 0
            : Math.Round((decimal)homework.Count(x => x.Status >= (int)HomeworkStudentStatus.Submitted) / homework.Count * 100, 2);

        dto.TodaySchedules = await _scheduleRepo.AsQueryable()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((s, c, t) => s.TeacherId == t.Id)
            .Where((s, c, t) => s.TenantId == CurrentUser.TenantId && s.StartTime >= today && s.StartTime < tomorrow && s.IsDeleted == false)
            .OrderBy((s, c, t) => s.StartTime)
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
                SourceType = s.SourceType
            })
            .ToListAsync();

        dto.PendingLeaves = await _leaveRequestRepo.AsQueryable()
            .InnerJoin<Schedule>((lr, s) => lr.ScheduleId == s.Id)
            .InnerJoin<Student>((lr, s, st) => lr.StudentId == st.Id)
            .Where((lr, s, st) => lr.TenantId == CurrentUser.TenantId && lr.Status == (int)LeaveRequestStatus.Pending && lr.IsDeleted == false)
            .OrderByDescending((lr, s, st) => lr.CreatedTime)
            .Select((lr, s, st) => new LeaveRequestDto
            {
                Id = lr.Id,
                ScheduleId = lr.ScheduleId,
                ScheduleStartTime = s.StartTime,
                StudentId = lr.StudentId,
                StudentName = st.RealName,
                Reason = lr.Reason ?? string.Empty,
                Status = lr.Status,
                ApproveRemark = lr.ApproveRemark,
                CreatedTime = lr.CreatedTime
            })
            .Take(10)
            .ToListAsync();

        return dto;
    }

    [Route("/api/admin/dashboard/today-schedules")]
    [HttpGet]
    public async Task<List<ScheduleListDto>> GetTodaySchedulesAsync()
    {
        CurrentUser.RequireAdmin();

        var today = GetChinaTodayUtc();
        var teacherId = GetScopedTeacherId();

        return await _scheduleRepo.AsQueryable()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((s, c, t) => s.TeacherId == t.Id)
            .Where((s, c, t) => s.TenantId == CurrentUser.TenantId && s.StartTime >= today &&
                                s.StartTime < today.AddDays(1) && s.IsDeleted == false)
            .WhereIF(teacherId.HasValue, (s, c, t) => s.TeacherId == teacherId!.Value)
            .OrderBy((s, c, t) => s.StartTime)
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
                SourceType = s.SourceType
            })
            .ToListAsync();
    }

    [Route("/api/admin/dashboard/attendance")]
    [HttpGet]
    public async Task<List<TrendPointDto>> GetAttendanceTrendAsync([FromQuery] int days = 7)
    {
        CurrentUser.RequireAdmin();

        var today = GetChinaTodayUtc();
        var teacherId = GetScopedTeacherId();
        return await BuildTrendAsync(today.AddDays(-(days - 1)), today.AddDays(1), teacherId);
    }

    [Route("/api/admin/dashboard/homework")]
    [HttpGet]
    public async Task<PagedResult<HomeworkAdminDto>> GetHomeworkAsync([FromQuery] PagedRequest query)
    {
        CurrentUser.RequireAdmin();

        RefAsync<int> total = 0;

        var teacherId = GetScopedTeacherId();

        var items = await _homeworkRepo.AsQueryable()
            .InnerJoin<Course>((h, c) => h.CourseId == c.Id)
            .InnerJoin<Teacher>((h, c, t) => h.TeacherId == t.Id)
            .Where((h, c, t) => h.TenantId == CurrentUser.TenantId && h.IsDeleted == false)
            .WhereIF(teacherId.HasValue, (h, c, t) => h.TeacherId == teacherId!.Value)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword), (h, c, t) => h.Title.Contains(query.Keyword!))
            .OrderByDescending((h, c, t) => h.CreatedTime)
            .Select((h, c, t) => new HomeworkAdminDto
            {
                Id = h.Id,
                Title = h.Title,
                CourseName = c.CourseName,
                TeacherName = t.RealName,
                Deadline = h.Deadline,
                CreatedTime = h.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        foreach (var item in items)
        {
            item.AssignedCount = await _homeworkStudentRepo.AsQueryable()
                .Where(x => x.HomeworkId == item.Id && x.IsDeleted == false)
                .CountAsync();

            item.SubmittedCount = await _homeworkStudentRepo.AsQueryable()
                .Where(x => x.HomeworkId == item.Id && x.IsDeleted == false &&
                            x.Status >= (int)HomeworkStudentStatus.Submitted)
                .CountAsync();
        }

        return new PagedResult<HomeworkAdminDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    private async Task<List<TrendPointDto>> BuildTrendAsync(DateTime from, DateTime to, long? teacherId = null)
    {
        if (!teacherId.HasValue)
        {
            var fromDate = from.AddHours(8).Date;
            var toDate = to.AddHours(8).Date;
            var rows = await _studentDailySnapshotRepo.AsQueryable()
                .Where(x => x.TenantId == CurrentUser.TenantId && x.Date >= fromDate && x.Date < toDate && x.IsDeleted == false)
                .GroupBy(x => x.Date)
                .Select(x => new TrendPointDto
                {
                    Date = x.Date.ToString("MM-dd"),
                    CourseCount = SqlFunc.AggregateSum(x.CourseCount),
                    AttendanceCount = SqlFunc.AggregateSum(x.AttendanceCount),
                    HomeworkSubmitCount = SqlFunc.AggregateSum(x.HomeworkSubmitCount)
                })
                .ToListAsync();

            if (rows.Count > 0)
            {
                return rows.OrderBy(x => x.Date).ToList();
            }
        }

        // 无快照时实时按月统计（doc 8.8 三层机制的第一层）；
        // 传 teacherId 时只统计该老师的课次（老师视角概览）
        var scheduleStmt = _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.StartTime >= from && x.StartTime < to);
        if (teacherId.HasValue)
        {
            scheduleStmt = scheduleStmt.Where(x => x.TeacherId == teacherId.Value);
        }

        var schedules = await scheduleStmt
            .Select(x => new { x.Id, x.StartTime })
            .ToListAsync();

        var scheduleIds = schedules.Select(x => x.Id).ToList();
        var attendance = scheduleIds.Count == 0
            ? new List<(long ScheduleId, int Status)>()
            : (await _attendanceRepo.AsQueryable()
                .Where(x => scheduleIds.Contains(x.ScheduleId) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => new { x.ScheduleId, x.Status })
                .ToListAsync())
              .Select(x => (x.ScheduleId, x.Status))
              .ToList();

        // CourseCount 在出勤率计算中作为「应到人次」分母，避免多学生班课出现 >100% 出勤率
        return schedules
            .GroupBy(x => x.StartTime.AddHours(8).ToString("MM-dd"))
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var ids = g.Select(s => s.Id).ToHashSet();
                var dayAtt = attendance.Where(a => ids.Contains(a.ScheduleId)).ToList();
                var presentCount = dayAtt.Count(a => a.Status is (int)AttendanceStatus.Present or (int)AttendanceStatus.Late);
                var expectedCount = dayAtt.Count(a => a.Status is (int)AttendanceStatus.Present or (int)AttendanceStatus.Late or (int)AttendanceStatus.Absent);
                return new TrendPointDto
                {
                    Date = g.Key,
                    CourseCount = expectedCount > 0 ? expectedCount : g.Count(),
                    AttendanceCount = presentCount
                };
            })
            .ToList();
    }
}
