using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Core.Infrastructure.SignalR;

/// <summary>
/// Group 名称集中定义，禁止客户端自行拼写（doc 9.2）
/// </summary>
public static class HubGroups
{
    public static string User(long userId) => $"user:{userId}";

    public static string Tenant(long tenantId) => $"tenant:{tenantId}";

    public static string Teacher(long teacherId) => $"teacher:{teacherId}";

    public static string Student(long studentId) => $"student:{studentId}";

    public static string Parent(long parentId) => $"parent:{parentId}";

    public static string Schedule(long scheduleId) => $"schedule:{scheduleId}";
}

/// <summary>
/// SignalR 实时通知 Hub（显式注入各实体 IRepository&lt;T&gt;）
/// </summary>
[Authorize]
public sealed class NotificationHub : Hub
{
    private readonly IRepository<Student> _students;
    private readonly IRepository<Parent> _parents;
    private readonly IRepository<ParentStudent> _parentStudents;
    private readonly IRepository<Schedule> _schedules;
    private readonly IRepository<ScheduleStudent> _scheduleStudents;
    private readonly IRepository<CourseTeacher> _courseTeachers;

    public NotificationHub(
        IRepository<Student> students,
        IRepository<Parent> parents,
        IRepository<ParentStudent> parentStudents,
        IRepository<Schedule> schedules,
        IRepository<ScheduleStudent> scheduleStudents,
        IRepository<CourseTeacher> courseTeachers)
    {
        _students = students;
        _parents = parents;
        _parentStudents = parentStudents;
        _schedules = schedules;
        _scheduleStudents = scheduleStudents;
        _courseTeachers = courseTeachers;
    }

    public override async Task OnConnectedAsync()
    {
        var user = Context.User;
        if (user?.Identity?.IsAuthenticated == true)
        {
            var userId = GetUserId(user);
            var tenantId = GetLongClaim(user, AppConstants.ClaimTypes.TenantId);

            if (userId.HasValue)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.User(userId.Value));
            }

            if (tenantId.HasValue &&
                (user.IsInRole(AppConstants.Role.SuperAdmin) ||
                 user.IsInRole(AppConstants.Role.TenantAdmin) ||
                 user.IsInRole(AppConstants.Role.Teacher)))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.Tenant(tenantId.Value));
            }

            var teacherId = GetLongClaim(user, "teacher_id");
            if (teacherId.HasValue)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.Teacher(teacherId.Value));
            }

            var studentId = GetLongClaim(user, "student_id");
            if (studentId.HasValue)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.Student(studentId.Value));
            }
            else if (userId.HasValue && tenantId.HasValue)
            {
                var boundStudentId = await _students.AsQueryable()
                    .Where(x => x.UserId == userId.Value && x.TenantId == tenantId.Value && x.IsDeleted == false)
                    .Select(x => x.Id)
                    .FirstAsync();

                if (boundStudentId != 0)
                {
                    await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.Student(boundStudentId));
                }
            }

            if (userId.HasValue && tenantId.HasValue)
            {
                var parentId = await _parents.AsQueryable()
                    .Where(x => x.UserId == userId.Value && x.TenantId == tenantId.Value && x.IsDeleted == false)
                    .Select(x => x.Id)
                    .FirstAsync();

                if (parentId != 0)
                {
                    await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.Parent(parentId));
                }
            }
        }

        await base.OnConnectedAsync();
    }

    /// <summary>订阅某一节课的实时事件：加入前必须校验租户与归属</summary>
    public async Task<HubJoinResult> JoinSchedule(long scheduleId)
    {
        if (!await CanJoinScheduleAsync(scheduleId))
        {
            return HubJoinResult.Failed("无权订阅该课程");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, HubGroups.Schedule(scheduleId));
        return HubJoinResult.Ok($"schedule:{scheduleId}");
    }

    public async Task LeaveSchedule(long scheduleId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, HubGroups.Schedule(scheduleId));
    }

    private async Task<bool> CanJoinScheduleAsync(long scheduleId)
    {
        var user = Context.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var tenantId = GetLongClaim(user, AppConstants.ClaimTypes.TenantId) ?? 0;
        var userId = GetUserId(user) ?? 0;
        var teacherId = GetLongClaim(user, "teacher_id");
        var studentId = GetLongClaim(user, "student_id");

        if (user.IsInRole(AppConstants.Role.SuperAdmin))
        {
            return await _schedules.AsQueryable()
                .AnyAsync(x => x.Id == scheduleId && x.IsDeleted == false);
        }

        if (tenantId <= 0)
        {
            return false;
        }

        var schedule = await _schedules.AsQueryable()
            .Where(x => x.Id == scheduleId && x.TenantId == tenantId && x.IsDeleted == false)
            .FirstAsync();

        if (schedule is null)
        {
            return false;
        }

        if (user.IsInRole(AppConstants.Role.TenantAdmin))
        {
            return true;
        }

        if (teacherId.HasValue)
        {
            if (schedule.TeacherId == teacherId.Value)
            {
                return true;
            }

            var isCoTeacher = await _courseTeachers.AsQueryable()
                .AnyAsync(x => x.CourseId == schedule.CourseId &&
                               x.TeacherId == teacherId.Value &&
                               x.TenantId == tenantId &&
                               x.IsDeleted == false);
            if (isCoTeacher)
            {
                return true;
            }
        }

        if (!studentId.HasValue && userId > 0)
        {
            var boundStudentId = await _students.AsQueryable()
                .Where(x => x.UserId == userId && x.TenantId == tenantId && x.IsDeleted == false)
                .Select(x => x.Id)
                .FirstAsync();
            if (boundStudentId > 0)
            {
                studentId = boundStudentId;
            }
        }

        if (studentId.HasValue)
        {
            return await _scheduleStudents.AsQueryable()
                .AnyAsync(x => x.ScheduleId == scheduleId && x.StudentId == studentId.Value &&
                               x.TenantId == tenantId && x.IsDeleted == false);
        }

        var childIds = await _parentStudents.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .Where((ps, p) =>
                p.UserId == userId &&
                p.TenantId == tenantId &&
                p.IsDeleted == false &&
                ps.TenantId == tenantId &&
                ps.Status == (int)CommonStatus.Enabled &&
                ps.IsDeleted == false)
            .Select((ps, p) => ps.StudentId)
            .ToListAsync();

        return childIds.Count > 0 && await _scheduleStudents.AsQueryable()
            .AnyAsync(x => x.ScheduleId == scheduleId &&
                           x.TenantId == tenantId &&
                           childIds.Contains(x.StudentId) &&
                           x.IsDeleted == false);
    }

    private static long? GetUserId(ClaimsPrincipal user)
        => GetLongClaim(user, AppConstants.ClaimTypes.UserId)
           ?? GetLongClaim(user, ClaimTypes.NameIdentifier);

    private static long? GetLongClaim(ClaimsPrincipal user, string claimType)
    {
        var value = user.FindFirst(claimType)?.Value;
        return long.TryParse(value, out var result) ? result : null;
    }
}

public sealed class HubJoinResult
{
    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;

    public string? Group { get; set; }

    public static HubJoinResult Ok(string group) => new() { Success = true, Group = group, Message = "已加入" };

    public static HubJoinResult Failed(string message) => new() { Success = false, Message = message };
}
