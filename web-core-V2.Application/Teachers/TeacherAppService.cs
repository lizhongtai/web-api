using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Statistics;
using web_core_V2.Application.Statistics.Dto;
using web_core_V2.Application.Teachers.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Application.Teachers;

/// <summary>老师管理与老师首页聚合服务（doc 3）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class TeacherAppService : ITeacherAppService, IDynamicApiController, IScoped
{
    private readonly IRepository<SysRole> _sysRoleRepo;
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IRepository<SysUserRole> _sysUserRoleRepo;
    private readonly IRepository<Teacher> _teacherRepo;

    private readonly StatisticsService _statisticsService;

    public TeacherAppService(
        StatisticsService statisticsService,
        IRepository<SysRole> sysRoleRepo,
        IRepository<SysUser> sysUserRepo,
        IRepository<SysUserRole> sysUserRoleRepo,
        IRepository<Teacher> teacherRepo)
    {
        _statisticsService = statisticsService;
        _sysRoleRepo = sysRoleRepo;
        _sysUserRepo = sysUserRepo;
        _sysUserRoleRepo = sysUserRoleRepo;
        _teacherRepo = teacherRepo;

    }

    [Route("/api/teachers")]
    [HttpGet]
    [RequireMenu("teachers")]
    public async Task<PagedResult<TeacherListDto>> GetPagedAsync([FromQuery] TeacherQueryInput query)
    {
        RefAsync<int> total = 0;

        var items = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                x => x.RealName.Contains(query.Keyword!) || x.TeacherNo.Contains(query.Keyword!) ||
                     (x.Mobile != null && x.Mobile.Contains(query.Keyword!)))
            .WhereIF(query.Status.HasValue, x => x.Status == query.Status!.Value)
            .OrderByDescending(x => x.CreatedTime)
            .Select(x => new TeacherListDto
            {
                Id = x.Id,
                UserId = x.UserId,
                TeacherNo = x.TeacherNo,
                RealName = x.RealName,
                Gender = x.Gender,
                Mobile = x.Mobile,
                Introduction = x.Introduction,
                DefaultDuration = x.DefaultDuration,
                Status = x.Status,
                CreatedTime = x.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        if (items.Count > 0)
        {
            var db = _teacherRepo.AsSugarClient();
            var tenantId = CurrentUser.TenantId;
            var teacherIds = items.Select(x => x.Id).ToList();

            // 1. 批量查询每位老师主讲或副讲的有效课程集合
            var primaryCourses = await db.Queryable<Course>()
                .Where(c => c.TenantId == tenantId && c.IsDeleted == false && teacherIds.Contains(c.TeacherId))
                .Select(c => new { c.TeacherId, CourseId = c.Id })
                .ToListAsync();

            var coCourses = await db.Queryable<CourseTeacher>()
                .InnerJoin<Course>((ct, c) => ct.CourseId == c.Id)
                .Where((ct, c) => ct.TenantId == tenantId && ct.IsDeleted == false &&
                                  c.TenantId == tenantId && c.IsDeleted == false &&
                                  teacherIds.Contains(ct.TeacherId))
                .Select((ct, c) => new { ct.TeacherId, ct.CourseId })
                .ToListAsync();

            var teacherCourseMap = teacherIds.ToDictionary(id => id, _ => new HashSet<long>());
            foreach (var row in primaryCourses)
            {
                if (teacherCourseMap.TryGetValue(row.TeacherId, out var set)) set.Add(row.CourseId);
            }
            foreach (var row in coCourses)
            {
                if (teacherCourseMap.TryGetValue(row.TeacherId, out var set)) set.Add(row.CourseId);
            }

            // 2. 批量查询这些课程下所有有效在读学员，按老师去重统计
            var allCourseIds = teacherCourseMap.Values.SelectMany(s => s).Distinct().ToList();
            var courseStudentMap = new Dictionary<long, List<long>>();
            if (allCourseIds.Count > 0)
            {
                var csRows = await db.Queryable<CourseStudent>()
                    .InnerJoin<Student>((cs, s) => cs.StudentId == s.Id)
                    .Where((cs, s) => cs.TenantId == tenantId && cs.IsDeleted == false &&
                                      s.TenantId == tenantId && s.IsDeleted == false &&
                                      allCourseIds.Contains(cs.CourseId))
                    .Select((cs, s) => new { cs.CourseId, cs.StudentId })
                    .ToListAsync();

                foreach (var row in csRows)
                {
                    if (!courseStudentMap.TryGetValue(row.CourseId, out var list))
                    {
                        list = [];
                        courseStudentMap[row.CourseId] = list;
                    }
                    list.Add(row.StudentId);
                }
            }

            foreach (var item in items)
            {
                var courseSet = teacherCourseMap[item.Id];
                item.CourseCount = courseSet.Count;
                var stuSet = new HashSet<long>();
                foreach (var cid in courseSet)
                {
                    if (courseStudentMap.TryGetValue(cid, out var sids))
                    {
                        foreach (var sid in sids) stuSet.Add(sid);
                    }
                }
                item.StudentCount = stuSet.Count;
            }
        }

        return new PagedResult<TeacherListDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/teachers")]
    [HttpPost]
    [OperationLog("Teacher", "Create")]
    [RequireMenu("teachers")]
    public async Task<long> CreateAsync([FromBody] TeacherInput input)
    {
        var now = DateTime.UtcNow;
        var mobile = input.Mobile?.Trim();
        if (!string.IsNullOrWhiteSpace(mobile))
        {
            if (!global::System.Text.RegularExpressions.Regex.IsMatch(mobile, @"^1\d{10}$"))
            {
                throw BusinessException.Param("老师手机号格式不正确");
            }

            await EnsureMobileUniqueAsync(mobile, excludeTeacherId: null, excludeUserId: input.UserId);
        }

        long userId = input.UserId ?? 0;
        if (userId == 0)
        {
            var user = new SysUser
            {
                TenantId = CurrentUser.TenantId,
                Nickname = input.RealName,
                Mobile = mobile,
                UserType = (int)UserType.Teacher,
                PasswordHash = Auth.AuthAppService.Hash(AppConstants.DefaultPassword),
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            };
            userId = await _sysUserRepo.Insertable(user).ExecuteReturnBigIdentityAsync();

            var role = await _sysRoleRepo.AsQueryable()
                .Where(x => x.TenantId == CurrentUser.TenantId && x.RoleCode == AppConstants.Role.Teacher)
                .FirstAsync();

            if (role is not null)
            {
                await _sysUserRoleRepo.Insertable(new SysUserRole
                {
                    TenantId = CurrentUser.TenantId,
                    UserId = userId,
                    RoleId = role.Id,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        var entity = new Teacher
        {
            UserId = userId,
            TeacherNo = string.IsNullOrWhiteSpace(input.TeacherNo) ? await GenerateTeacherNoAsync() : input.TeacherNo,
            RealName = input.RealName,
            Gender = input.Gender,
            Birthday = input.Birthday,
            Mobile = mobile,
            Introduction = input.Introduction,
            DefaultDuration = input.DefaultDuration,
            Status = input.Status
        };
        CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

        return await _teacherRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();
    }

    [Route("/api/teachers/{id:long}")]
    [HttpPut]
    [OperationLog("Teacher", "Update")]
    [RequireMenu("teachers")]
    public async Task<long> UpdateTeacherAsync(long id, [FromBody] TeacherInput input)
    {
        var entity = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("老师不存在");

        if (!CurrentUser.IsSuperAdmin && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) &&
            CurrentUser.TeacherId != id)
        {
            throw BusinessException.Forbidden("无权修改其他老师资料");
        }

        var mobile = input.Mobile?.Trim();
        if (!string.IsNullOrWhiteSpace(mobile))
        {
            if (!global::System.Text.RegularExpressions.Regex.IsMatch(mobile, @"^1\d{10}$"))
            {
                throw BusinessException.Param("老师手机号格式不正确");
            }

            await EnsureMobileUniqueAsync(mobile, excludeTeacherId: id, excludeUserId: entity.UserId);
        }

        entity.RealName = input.RealName;
        entity.Gender = input.Gender;
        entity.Birthday = input.Birthday;
        entity.Mobile = mobile;
        entity.Introduction = input.Introduction;
        entity.DefaultDuration = input.DefaultDuration;
        entity.Status = input.Status;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _teacherRepo.Updateable(entity).ExecuteCommandAsync();

        if (entity.UserId > 0)
        {
            var boundUser = await _sysUserRepo.AsQueryable()
                .Where(x => x.Id == entity.UserId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .FirstAsync();
            if (boundUser is not null && !AppConstants.IsBuiltInAdmin(boundUser.Nickname, boundUser.Mobile) &&
                (boundUser.Mobile != mobile || boundUser.Nickname != input.RealName))
            {
                boundUser.Mobile = mobile;
                boundUser.Nickname = input.RealName;
                CurrentUser.FillUpdate(boundUser, CurrentUser.UserId);
                await _sysUserRepo.Updateable(boundUser)
                    .UpdateColumns(x => new { x.Mobile, x.Nickname, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }
        }

        return id;
    }

    private async Task EnsureMobileUniqueAsync(string mobile, long? excludeTeacherId, long? excludeUserId)
    {
        var tid = CurrentUser.TenantId;
        var userExists = await _sysUserRepo.AsQueryable()
            .Where(x => x.TenantId == tid && x.IsDeleted == false && x.Mobile == mobile)
            .WhereIF(excludeUserId.HasValue && excludeUserId.Value > 0, x => x.Id != excludeUserId!.Value)
            .AnyAsync();
        if (userExists)
        {
            throw BusinessException.Param("该手机号已被其他账号使用，不能重复录入");
        }

        var teacherExists = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == tid && x.IsDeleted == false && x.Mobile == mobile)
            .WhereIF(excludeTeacherId.HasValue, x => x.Id != excludeTeacherId!.Value)
            .AnyAsync();
        if (teacherExists)
        {
            throw BusinessException.Param("该手机号已被其他老师使用，不能重复录入");
        }
    }

    [Route("/api/teachers/{id:long}")]
    [HttpDelete]
    [OperationLog("Teacher", "Delete")]
    [RequireMenu("teachers")]
    public async Task<bool> DeleteTeacherAsync(long id)
    {

        var entity = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("老师不存在");

        entity.IsDeleted = true;
        entity.Status = (int)CommonStatus.Disabled;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _teacherRepo.Updateable(entity)
            .UpdateColumns(x => new { x.IsDeleted, x.Status, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();
            return true;
    }

    [Route("/api/teachers/options")]
    [Authorize(Roles = $"{AppConstants.Role.SuperAdmin},{AppConstants.Role.TenantAdmin},{AppConstants.Role.Teacher}")]
    [HttpGet]
    public async Task<List<TeacherListDto>> GetOptionsAsync()
    {
        var stmt = _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled);

        if (!CurrentUser.IsAdmin && CurrentUser.GetTeacherId() is long selfTeacherId)
        {
            stmt = stmt.Where(x => x.Id == selfTeacherId);
        }

        return await stmt
            .OrderBy(x => x.RealName)
            .Select(x => new TeacherListDto
            {
                Id = x.Id,
                UserId = x.UserId,
                RealName = x.RealName,
                TeacherNo = x.TeacherNo,
                Gender = x.Gender
            })
            .ToListAsync();
    }

    private async Task<string> GenerateTeacherNoAsync()
    {
        var max = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId)
            .MaxAsync(x => x.TeacherNo);

        var sequence = 1;
        if (!string.IsNullOrEmpty(max) && max.StartsWith("T") && int.TryParse(max[1..], out var parsed))
        {
            sequence = parsed + 1;
        }

        return $"T{sequence:000000}";
    }

    [Route("/api/teacher/dashboard")]
    [Authorize(Roles = $"{AppConstants.Role.SuperAdmin},{AppConstants.Role.TenantAdmin},{AppConstants.Role.Teacher}")]
    [HttpGet]
    public Task<TeacherDashboardDto> GetDashboardAsync()
        => _statisticsService.GetTeacherDashboardAsync();
}
