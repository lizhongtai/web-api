using Furion.DependencyInjection;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// 租户内学生/家长数据范围校验服务（替代原 TenantServiceBase 的数据库权限查询方法，按需注入）。
/// </summary>
public interface IDataScopeService
{
    Task<long> RequireStudentIdAsync();

    Task<bool> StudentBelongsToTeacherAsync(long studentId, long teacherId);

    Task<List<long>> GetMyChildIdsAsync();

    Task<bool> IsMyChildAsync(long studentId);

    Task<bool> CanAccessStudentAsync(long studentId);

    Task<Student> RequireStudentReadAccessAsync(long studentId);

    Task<long> ResolveScopedStudentIdAsync(long? requestedStudentId);
}

public sealed class DataScopeService : IDataScopeService, IScoped
{
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo;
    private readonly IRepository<CourseTeacher> _courseTeacherRepo;

    public DataScopeService(
        IRepository<Student> studentRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<ParentStudent> parentStudentRepo,
        IRepository<CourseTeacher> courseTeacherRepo)
    {
        _studentRepo = studentRepo;
        _scheduleRepo = scheduleRepo;
        _parentStudentRepo = parentStudentRepo;
        _courseTeacherRepo = courseTeacherRepo;
    }

    /// <summary>当前账号的学生档案 Id</summary>
    public async Task<long> RequireStudentIdAsync()
    {
        if (CurrentUser.StudentId.HasValue)
        {
            return CurrentUser.StudentId.Value;
        }

        var student = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.UserId == CurrentUser.UserId && x.IsDeleted == false)
            .FirstAsync();

        return student?.Id ?? throw BusinessException.Forbidden("当前账号不是学生，或未绑定学生档案");
    }

    /// <summary>校验老师是否有权访问该学生（课程花名册或实际授课课次任一成立即可）</summary>
    public async Task<bool> StudentBelongsToTeacherAsync(long studentId, long teacherId)
    {
        var tenantId = CurrentUser.TenantId;
        var byCourse = await _studentRepo.AsQueryable()
            .InnerJoin<CourseStudent>((s, cs) => s.Id == cs.StudentId)
            .InnerJoin<Course>((s, cs, c) => cs.CourseId == c.Id)
            .Where((s, cs, c) =>
                s.Id == studentId &&
                s.TenantId == tenantId &&
                s.IsDeleted == false &&
                cs.TenantId == tenantId &&
                cs.IsDeleted == false &&
                c.TenantId == tenantId &&
                c.TeacherId == teacherId &&
                c.IsDeleted == false)
            .AnyAsync();

        if (byCourse)
        {
            return true;
        }

        var byCoTeacher = await _courseTeacherRepo.AsQueryable()
            .InnerJoin<Course>((ct, c) => ct.CourseId == c.Id)
            .InnerJoin<CourseStudent>((ct, c, cs) => c.Id == cs.CourseId)
            .Where((ct, c, cs) =>
                ct.TenantId == tenantId &&
                ct.TeacherId == teacherId &&
                ct.IsDeleted == false &&
                c.TenantId == tenantId &&
                c.IsDeleted == false &&
                cs.TenantId == tenantId &&
                cs.StudentId == studentId &&
                cs.IsDeleted == false)
            .AnyAsync();

        if (byCoTeacher)
        {
            return true;
        }

        return await _scheduleRepo.AsQueryable()
            .InnerJoin<ScheduleStudent>((sc, ss) => sc.Id == ss.ScheduleId)
            .Where((sc, ss) =>
                ss.StudentId == studentId &&
                ss.TenantId == tenantId &&
                sc.TeacherId == teacherId &&
                sc.TenantId == tenantId &&
                ss.IsDeleted == false &&
                sc.IsDeleted == false &&
                sc.Status != (int)ScheduleStatus.Cancelled)
            .AnyAsync();
    }

    /// <summary>当前账号（家长）名下孩子的学生 Id 列表</summary>
    public async Task<List<long>> GetMyChildIdsAsync()
    {
        var tenantId = CurrentUser.TenantId;
        var userId = CurrentUser.UserId;
        return await _parentStudentRepo.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .Where((ps, p) =>
                p.UserId == userId &&
                p.TenantId == tenantId &&
                ps.TenantId == tenantId &&
                ps.IsDeleted == false &&
                ps.Status == (int)CommonStatus.Enabled &&
                p.IsDeleted == false)
            .Select((ps, p) => ps.StudentId)
            .Distinct()
            .ToListAsync();
    }

    /// <summary>当前账号是否为该学生的家长（亲子绑定且启用）</summary>
    public async Task<bool> IsMyChildAsync(long studentId)
    {
        var tenantId = CurrentUser.TenantId;
        var userId = CurrentUser.UserId;
        return await _parentStudentRepo.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .Where((ps, p) =>
                p.UserId == userId &&
                p.TenantId == tenantId &&
                ps.StudentId == studentId &&
                ps.TenantId == tenantId &&
                ps.IsDeleted == false &&
                ps.Status == (int)CommonStatus.Enabled &&
                p.IsDeleted == false)
            .AnyAsync();
    }

    /// <summary>是否有权「读取」该学生</summary>
    public async Task<bool> CanAccessStudentAsync(long studentId)
    {
        if (CurrentUser.IsAdmin)
        {
            return true;
        }

        if (CurrentUser.StudentId.HasValue && CurrentUser.StudentId.Value == studentId)
        {
            return true;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            var teacherId = CurrentUser.GetTeacherId();
            if (teacherId.HasValue && await StudentBelongsToTeacherAsync(studentId, teacherId.Value))
            {
                return true;
            }
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            if (await IsMyChildAsync(studentId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>取学生并校验「读」归属：不存在抛 404，无权抛 403</summary>
    public async Task<Student> RequireStudentReadAccessAsync(long studentId)
    {
        var student = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        if (student is null)
        {
            throw BusinessException.NotFound();
        }

        if (!await CanAccessStudentAsync(studentId))
        {
            throw BusinessException.Forbidden("无权访问该学生");
        }

        return student;
    }

    /// <summary>解析家长端 / 学生端查询里的 studentId</summary>
    public async Task<long> ResolveScopedStudentIdAsync(long? requestedStudentId)
    {
        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            var childIds = await GetMyChildIdsAsync();
            if (childIds.Count == 0)
            {
                throw BusinessException.Forbidden("当前账号未绑定孩子");
            }

            if (requestedStudentId.HasValue)
            {
                if (!childIds.Contains(requestedStudentId.Value))
                {
                    throw BusinessException.Forbidden("无权查看该学生");
                }

                return requestedStudentId.Value;
            }

            return childIds[0];
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Student) && !CurrentUser.IsSuperAdmin)
        {
            var selfId = await RequireStudentIdAsync();
            if (requestedStudentId.HasValue && requestedStudentId.Value != selfId)
            {
                throw BusinessException.Forbidden("无权查看其他学生");
            }

            return selfId;
        }

        return requestedStudentId ?? throw BusinessException.Param("请指定 studentId");
    }
}
