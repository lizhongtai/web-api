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
                StudentCount = SqlFunc.Subqueryable<Student>()
                    .Where(s => s.TenantId == CurrentUser.TenantId && s.IsDeleted == false &&
                        SqlFunc.Subqueryable<CourseStudent>()
                            .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
                            .Where((cs, c) => cs.StudentId == s.Id && cs.IsDeleted == false && c.IsDeleted == false &&
                                (c.TeacherId == x.Id ||
                                 SqlFunc.Subqueryable<CourseTeacher>()
                                     .Where(ct => ct.CourseId == c.Id && ct.TeacherId == x.Id && ct.IsDeleted == false)
                                     .Any()))
                            .Any())
                    .Count(),
                CourseCount = SqlFunc.Subqueryable<Course>()
                    .Where(c => c.TenantId == CurrentUser.TenantId && c.IsDeleted == false &&
                        (c.TeacherId == x.Id ||
                         SqlFunc.Subqueryable<CourseTeacher>()
                             .Where(ct => ct.CourseId == c.Id && ct.TeacherId == x.Id && ct.IsDeleted == false)
                             .Any()))
                    .Count(),
                CreatedTime = x.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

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

        long userId = input.UserId ?? 0;
        if (userId == 0)
        {
            var user = new SysUser
            {
                TenantId = CurrentUser.TenantId,
                Nickname = input.RealName,
                Mobile = input.Mobile,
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
            Mobile = input.Mobile,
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

        entity.RealName = input.RealName;
        entity.Gender = input.Gender;
        entity.Birthday = input.Birthday;
        entity.Mobile = input.Mobile;
        entity.Introduction = input.Introduction;
        entity.DefaultDuration = input.DefaultDuration;
        entity.Status = input.Status;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _teacherRepo.Updateable(entity).ExecuteCommandAsync();
            return id;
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
