using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Statistics;
using web_core_V2.Application.Statistics.Dto;
using web_core_V2.Application.Students.Dto;
using web_core_V2.Application.Study.Dto;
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

namespace web_core_V2.Application.Students;

/// <summary>学生管理与学生/家长首页聚合服务（doc 23 / doc 42）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class StudentAppService : IStudentAppService, IDynamicApiController, IScoped
{
    private readonly ILogger<StudentAppService> _logger;

    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<CourseStudent> _courseStudentRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo;
    private readonly IRepository<SysRole> _sysRoleRepo;
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IRepository<SysUserRole> _sysUserRoleRepo;

    private readonly IDataScopeService _dataScope;

    private readonly IWeChatService _weChat;
    private readonly StatisticsService _statisticsService;

    public StudentAppService(
        IWeChatService weChat,
        StatisticsService statisticsService,
        IDataScopeService dataScope,
        ILogger<StudentAppService> logger,
        IRepository<Attendance> attendanceRepo,
        IRepository<CourseStudent> courseStudentRepo,
        IRepository<HomeworkStudent> homeworkStudentRepo,
        IRepository<ParentStudent> parentStudentRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<Student> studentRepo,
        IRepository<StudyRecord> studyRecordRepo,
        IRepository<SysRole> sysRoleRepo,
        IRepository<SysUser> sysUserRepo,
        IRepository<SysUserRole> sysUserRoleRepo)
    {
        _weChat = weChat;
        _statisticsService = statisticsService;
        _dataScope = dataScope;
        _attendanceRepo = attendanceRepo;
        _courseStudentRepo = courseStudentRepo;
        _homeworkStudentRepo = homeworkStudentRepo;
        _parentStudentRepo = parentStudentRepo;
        _scheduleRepo = scheduleRepo;
        _studentRepo = studentRepo;
        _studyRecordRepo = studyRecordRepo;
        _sysRoleRepo = sysRoleRepo;
        _sysUserRepo = sysUserRepo;
        _sysUserRoleRepo = sysUserRoleRepo;

        _logger = logger;
    }

    [Route("/api/students")]
    [HttpGet]
    public async Task<PagedResult<StudentListDto>> GetPagedAsync([FromQuery] StudentQueryInput query)
    {
        RefAsync<int> total = 0;

        var stmt = _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                x => x.RealName.Contains(query.Keyword!) || x.StudentNo.Contains(query.Keyword!) ||
                     (x.Mobile != null && x.Mobile.Contains(query.Keyword!)))
            .WhereIF(!string.IsNullOrWhiteSpace(query.Grade), x => x.Grade == query.Grade)
            .WhereIF(query.Status.HasValue, x => x.Status == query.Status!.Value);

        // 数据权限：老师看「自己课程下的学生」+「自己录入的学生」。
        // 后者是关键：老师新建学生时尚未排课，旧逻辑只认任课关系 → 刚建的学生当场看不见。
        // 另需排除管理员身份（种子账号可能同时持有 TENANT_ADMIN）
        if (CurrentUser.IsInRole(AppConstants.Role.Teacher)
            && !CurrentUser.IsSuperAdmin
            && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            var teacherId = CurrentUser.GetTeacherId();
            if (teacherId.HasValue)
            {
                var coCourseIds = await _studentRepo.AsSugarClient().Queryable<CourseTeacher>()
                    .Where(ct => ct.TenantId == CurrentUser.TenantId && ct.TeacherId == teacherId.Value && ct.IsDeleted == false)
                    .Select(ct => ct.CourseId)
                    .Distinct()
                    .ToListAsync();

                // 花名册（主讲或副讲课程）∨ 课次（上过该老师的课）∨ 我录入的
                stmt = stmt.Where(x => x.CreatedUserId == CurrentUser.UserId
                    || SqlFunc.Subqueryable<CourseStudent>()
                        .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
                        .Where((cs, c) => cs.StudentId == x.Id && cs.IsDeleted == false && c.IsDeleted == false &&
                            (c.TeacherId == teacherId.Value || coCourseIds.Contains(c.Id)))
                        .Any()
                    || SqlFunc.Subqueryable<ScheduleStudent>()
                        .InnerJoin<Schedule>((ss, sc) => ss.ScheduleId == sc.Id)
                        .Where((ss, sc) => ss.StudentId == x.Id && sc.TeacherId == teacherId.Value &&
                            ss.IsDeleted == false && sc.IsDeleted == false)
                        .Any());
            }
            else
            {
                stmt = stmt.Where(x => x.CreatedUserId == CurrentUser.UserId);
            }
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Student) && !CurrentUser.IsSuperAdmin)
        {
            // 学生：只看自己（小程序学生端不展示学员列表，这里兜底防越权）
            var selfId = await _dataScope.RequireStudentIdAsync();
            stmt = stmt.Where(x => x.Id == selfId);
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            // 家长：只看自己已绑定的孩子
            var childIds = await _dataScope.GetMyChildIdsAsync();
            stmt = childIds.Count == 0
                ? stmt.Where(x => false)
                : stmt.Where(x => childIds.Contains(x.Id));
        }

        if (query.CourseId.HasValue)
        {
            stmt = stmt.Where(x => SqlFunc.Subqueryable<CourseStudent>()
                .Where(cs => cs.StudentId == x.Id && cs.CourseId == query.CourseId.Value && cs.IsDeleted == false)
                .Any());
        }

        var list = await stmt
            .OrderByDescending(x => x.CreatedTime)
            .Select(x => new StudentListDto
            {
                Id = x.Id,
                StudentNo = x.StudentNo,
                RealName = x.RealName,
                Gender = x.Gender,
                Mobile = x.Mobile,
                SchoolName = x.SchoolName,
                Grade = x.Grade,
                Status = x.Status,
                UserId = x.UserId,
                RemainingHours = SqlFunc.Subqueryable<StudentCourseAccount>()
                    .Where(a => a.StudentId == x.Id && a.IsDeleted == false)
                    .Sum(a => a.RemainingHours),
                CreatedTime = x.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        // 是否绑定微信在内存中计算（见 StudentListDto.Bound 注释：SQL 投影中不能写谓词）
        foreach (var item in list)
        {
            item.Bound = item.UserId.HasValue;
        }

        await FillParentsTextAsync(list);

        return new PagedResult<StudentListDto>
        {
            Items = list,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>
    /// 家长列文案：最多两位、以「/」分隔（web 学生管理表格）。
    /// 优先显示父亲与母亲；两者凑不齐时，在已绑定家长里随机补位，
    /// 避免「四个祖辈」这类长列表把表格撑变形。
    /// </summary>
    private async Task FillParentsTextAsync(List<StudentListDto> list)
    {
        if (list.Count == 0)
        {
            return;
        }

        var studentIds = list.Select(x => x.Id).ToList();

        var rows = await _parentStudentRepo.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .LeftJoin<SysUser>((ps, p, u) => p.UserId == u.Id && u.IsDeleted == false)
            .Where((ps, p, u) => studentIds.Contains(ps.StudentId) &&
                                 ps.TenantId == CurrentUser.TenantId && ps.IsDeleted == false &&
                                 p.IsDeleted == false)
            .Select((ps, p, u) => new
            {
                ps.StudentId,
                ParentId = p.Id,
                p.RealName,
                p.Mobile,
                p.UserId,
                ps.Relation,
                p.RelationDefault,
                ps.IsDefault,
                ps.CreatedTime,
                AvatarUrl = u.AvatarUrl
            })
            .ToListAsync();

        if (rows.Count == 0)
        {
            return;
        }

        var map = new Dictionary<long, List<(long ParentId, string Name, string? Mobile, long UserId, string Relation, bool IsDefault, DateTime CreatedTime, string? AvatarUrl)>>();
        foreach (var r in rows)
        {
            if (!map.TryGetValue(r.StudentId, out var listOfParents))
            {
                listOfParents = [];
                map[r.StudentId] = listOfParents;
            }

            var relRaw = (r.Relation ?? string.Empty).Trim();
            var relDefault = (r.RelationDefault ?? string.Empty).Trim();
            var effectiveRel = (!string.IsNullOrEmpty(relRaw) && relRaw != "家长")
                ? relRaw
                : (!string.IsNullOrEmpty(relDefault) ? relDefault : relRaw);

            listOfParents.Add((r.ParentId, r.RealName, r.Mobile, r.UserId, effectiveRel, r.IsDefault, r.CreatedTime, r.AvatarUrl));
        }

        var rnd = new Random();

        foreach (var item in list)
        {
            if (!map.TryGetValue(item.Id, out var parents) || parents.Count == 0)
            {
                item.Parents = string.Empty;
                item.ParentList = [];
                continue;
            }

            // 父亲/母亲优先，其次默认联系人，其后按绑定时间
            var ordered = parents
                .OrderByDescending(x => x.Relation is "父亲" or "母亲")
                .ThenByDescending(x => x.IsDefault)
                .ThenBy(x => x.CreatedTime)
                .ToList();

            item.ParentList = ordered.Select(x => new StudentParentDto
            {
                ParentId = x.ParentId,
                RealName = x.Name,
                Mobile = x.Mobile,
                Relation = string.IsNullOrWhiteSpace(x.Relation) ? "监护人" : x.Relation,
                IsDefault = x.IsDefault,
                WechatBound = x.UserId > 0,
                AvatarUrl = x.AvatarUrl
            }).ToList();

            static string FormatParentLabel(string name, string rel) =>
                string.IsNullOrWhiteSpace(rel) ? name : $"{name}({rel})";

            if (ordered.Count == 1)
            {
                item.Parents = FormatParentLabel(ordered[0].Name, ordered[0].Relation);
                continue;
            }

            var picked = ordered
                .Where(x => x.Relation is "父亲" or "母亲")
                .Take(2)
                .ToList();

            if (picked.Count < 2)
            {
                var pool = ordered.Where(x => !picked.Contains(x)).ToList();
                while (picked.Count < 2 && pool.Count > 0)
                {
                    var pick = pool[rnd.Next(pool.Count)];
                    picked.Add(pick);
                    pool.Remove(pick);
                }
            }

            item.Parents = string.Join('/', picked.Select(x => FormatParentLabel(x.Name, x.Relation)));
        }
    }

    [Route("/api/students/{id:long}")]
    [HttpGet]
    public async Task<StudentDetailDto> GetAsync(long id)
    {
        // 读权限：管理员 / 任课老师 / 学生本人 / 已绑定家长（此前只校验老师 → 家长与学生可越权查看任意学员）
        var entity = await _dataScope.RequireStudentReadAccessAsync(id);

        var detail = new StudentDetailDto
        {
            Id = entity.Id,
            StudentNo = entity.StudentNo,
            RealName = entity.RealName,
            Gender = entity.Gender,
            Mobile = entity.Mobile,
            SchoolName = entity.SchoolName,
            Grade = entity.Grade,
            Status = entity.Status,
            Bound = entity.UserId.HasValue,
            Birthday = entity.Birthday,
            LearningGoal = entity.LearningGoal,
            Remark = entity.Remark,
            UserId = entity.UserId,
            CreatedTime = entity.CreatedTime
        };

        detail.Courses = await _courseStudentRepo.AsQueryable()
            .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
            .LeftJoin<StudentCourseAccount>((cs, c, a) =>
                a.StudentId == cs.StudentId && a.CourseId == cs.CourseId && a.IsDeleted == false)
            .LeftJoin<Teacher>((cs, c, a, t) => c.TeacherId == t.Id && t.IsDeleted == false)
            .Where((cs, c, a, t) => cs.StudentId == id && cs.TenantId == CurrentUser.TenantId && cs.IsDeleted == false && c.IsDeleted == false)
            .Select((cs, c, a, t) => new StudentCourseDto
            {
                CourseId = c.Id,
                CourseName = c.CourseName,
                Subject = c.Subject,
                TeacherName = t.RealName,
                RemainingHours = a.RemainingHours,
                TotalHours = a.TotalHours,
                UsedHours = a.UsedHours
            })
            .ToListAsync();

        // 头像取绑定微信用户：未绑定就没有，前端回退姓名首字
        if (entity.UserId.HasValue)
        {
            detail.AvatarUrl = await _sysUserRepo.AsQueryable()
                .Where(u => u.Id == entity.UserId.Value)
                .Select(u => u.AvatarUrl)
                .FirstAsync();
        }

        detail.RemainingHours = detail.Courses.Sum(x => x.RemainingHours);

        // 绑定的家长列表（含默认联系人在前、绑定时间倒序），供小程序端详情页展示
        var rawDetailParents = await _parentStudentRepo.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .LeftJoin<SysUser>((ps, p, u) => p.UserId == u.Id && u.IsDeleted == false)
            .Where((ps, p, u) => ps.StudentId == id && ps.TenantId == CurrentUser.TenantId
                && ps.IsDeleted == false && ps.Status == (int)CommonStatus.Enabled
                && p.IsDeleted == false)
            .OrderByDescending((ps, p, u) => ps.IsDefault)
            .OrderByDescending((ps, p, u) => ps.CreatedTime)
            .Select((ps, p, u) => new
            {
                ParentId = p.Id,
                p.RealName,
                p.Mobile,
                ps.Relation,
                p.RelationDefault,
                ps.IsDefault,
                p.Remark,
                p.UserId,
                AvatarUrl = u.AvatarUrl
            })
            .ToListAsync();

        detail.Parents = rawDetailParents.Select(r =>
        {
            var relRaw = (r.Relation ?? string.Empty).Trim();
            var relDefault = (r.RelationDefault ?? string.Empty).Trim();
            var effectiveRel = (!string.IsNullOrEmpty(relRaw) && relRaw != "家长")
                ? relRaw
                : (!string.IsNullOrEmpty(relDefault) ? relDefault : relRaw);
            return new StudentParentDto
            {
                ParentId = r.ParentId,
                RealName = r.RealName,
                Mobile = r.Mobile,
                Relation = string.IsNullOrWhiteSpace(effectiveRel) ? "监护人" : effectiveRel,
                IsDefault = r.IsDefault,
                Remark = r.Remark,
                UserId = r.UserId,
                WechatBound = r.UserId != 0,
                AvatarUrl = r.AvatarUrl
            };
        }).ToList();

        return detail;
    }

    [Route("/api/students")]
    [HttpPost]
    [OperationLog("Student", "Create")]
    public async Task<long> CreateAsync([FromBody] CreateStudentInput input)
    {
        if (string.IsNullOrWhiteSpace(input.StudentNo))
        {
            input.StudentNo = await GenerateStudentNoAsync();
        }

        if (await _studentRepo.AsQueryable()
                .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.StudentNo == input.StudentNo && x.IsDeleted == false))
        {
            throw new BusinessException(ErrorCode.AlreadyExists, "学号已存在");
        }

        var entity = new Student
        {
            StudentNo = input.StudentNo,
            RealName = input.RealName,
            Gender = input.Gender,
            Birthday = input.Birthday,
            Mobile = input.Mobile,
            SchoolName = input.SchoolName,
            Grade = input.Grade,
            LearningGoal = input.LearningGoal,
            Remark = input.Remark,
            Status = (int)CommonStatus.Enabled
        };

        CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

        var newId = 0L;
        var tran = await _studentRepo.AsSugarClient().Ado.UseTranAsync(async () =>
        {
            if (!string.IsNullOrWhiteSpace(input.Mobile))
            {
                entity.UserId = await EnsureStudentLoginAsync(entity, input.Mobile);
            }

            newId = await _studentRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();
        });
        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("创建学生失败");
        }

        return newId;
    }

    [Route("/api/students/{id:long}")]
    [HttpPut]
    [OperationLog("Student", "Update")]
    public async Task<long> UpdateStudentAsync(long id, [FromBody] UpdateStudentInput input)
    {
        var entity = await GetOwnedAsync(id);

        if (!string.IsNullOrWhiteSpace(input.StudentNo) &&
            !string.Equals(input.StudentNo.Trim(), entity.StudentNo, StringComparison.OrdinalIgnoreCase))
        {
            var newNo = input.StudentNo.Trim();
            var dupNo = await _studentRepo.AsQueryable()
                .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.StudentNo == newNo && x.Id != id);
            if (dupNo)
            {
                throw new BusinessException(ErrorCode.AlreadyExists, "该学号已被其他学生使用");
            }
            entity.StudentNo = newNo;
        }
        entity.RealName = input.RealName;
        entity.Gender = input.Gender;
        entity.Birthday = input.Birthday;
        entity.Mobile = input.Mobile;
        entity.SchoolName = input.SchoolName;
        entity.Grade = input.Grade;
        entity.LearningGoal = input.LearningGoal;
        entity.Remark = input.Remark;
        entity.Status = input.Status;

        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        // 后续补填/更换手机号 → 同步登录账号（新建绑定或更新已绑账号的手机号），
        // 保证「录入时没手机、之后补填」的学生也能用手机号登录（用户需求 2026-10-16）
        if (!string.IsNullOrWhiteSpace(input.Mobile))
        {
            var uid = await EnsureStudentLoginAsync(entity, input.Mobile);
            if (uid > 0)
            {
                entity.UserId = uid;
            }
        }

        await _studentRepo.Updateable(entity).ExecuteCommandAsync();
            return id;
    }

    /// <summary>
    /// 确保学生有可登录的账号（手机号即小程序登录账号）。
    /// 学生可能没有手机（靠家长账号代看作业），因此**手机号选填**：
    /// 有值才建账号/复用账号；已绑定账号时同步手机号与昵称（换号、改名跟随档案）。
    /// 返回绑定的 SysUser.Id；手机号为空返回 0（不建账号）。
    /// </summary>
    private async Task<long> EnsureStudentLoginAsync(Student entity, string? mobile)
    {
        if (string.IsNullOrWhiteSpace(mobile))
        {
            return entity.UserId ?? 0;
        }

        mobile = mobile.Trim();
        if (!global::System.Text.RegularExpressions.Regex.IsMatch(mobile, @"^1\d{10}$"))
        {
            throw BusinessException.Param("学生手机号格式不正确");
        }

        var now = DateTime.UtcNow;

        // 已绑定账号：换号/改名/启用对齐。新号若已被他人占用必须拦下
        if (entity.UserId.HasValue && entity.UserId.Value > 0)
        {
            var occupied = await _sysUserRepo.AsQueryable()
                .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                               x.Mobile == mobile && x.Id != entity.UserId.Value);
            if (occupied)
            {
                throw BusinessException.Param("该手机号已被其它账号使用");
            }

            var bound = await _sysUserRepo.AsQueryable()
                .Where(x => x.Id == entity.UserId.Value && x.IsDeleted == false)
                .FirstAsync();
            if (bound is not null &&
                (bound.Mobile != mobile || bound.Nickname != entity.RealName || bound.Status != (int)CommonStatus.Enabled))
            {
                bound.Mobile = mobile;
                bound.Nickname = entity.RealName;
                bound.Status = (int)CommonStatus.Enabled;
                CurrentUser.FillUpdate(bound, CurrentUser.UserId);
                await _sysUserRepo.Updateable(bound)
                    .UpdateColumns(x => new { x.Mobile, x.Nickname, x.Status, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }

            return entity.UserId.Value;
        }

        // 未绑定：按手机号找可复用账号——避免影子账号（登录命中旧号，昵称永远不同步）
        var existing = await _sysUserRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Mobile == mobile)
            .OrderBy(x => x.Id)
            .FirstAsync();

        if (existing is not null)
        {
            if (existing.UserType != (int)UserType.Student)
            {
                throw BusinessException.Param("该手机号已被家长/教师账号占用，不能作为学生登录账号");
            }

            var boundToOther = await _studentRepo.AsQueryable()
                .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                               x.UserId == existing.Id && x.Id != entity.Id);
            if (boundToOther)
            {
                throw BusinessException.Param("该手机号已绑定其他学生");
            }

            if (existing.Nickname != entity.RealName || existing.Status != (int)CommonStatus.Enabled)
            {
                existing.Nickname = entity.RealName;
                existing.Status = (int)CommonStatus.Enabled;
                CurrentUser.FillUpdate(existing, CurrentUser.UserId);
                await _sysUserRepo.Updateable(existing)
                    .UpdateColumns(x => new { x.Nickname, x.Status, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }

            await EnsureStudentRoleAsync(existing.Id, now);
            return existing.Id;
        }

        // 新建登录账号（默认密码与全系统种子一致）
        var user = new SysUser
        {
            TenantId = CurrentUser.TenantId,
            Nickname = entity.RealName,
            Mobile = mobile,
            UserType = (int)UserType.Student,
            PasswordHash = Auth.AuthAppService.Hash(AppConstants.DefaultPassword),
            Status = (int)CommonStatus.Enabled,
            CreatedTime = now
        };
        user.Id = await _sysUserRepo.Insertable(user).ExecuteReturnBigIdentityAsync();
        await EnsureStudentRoleAsync(user.Id, now);
        return user.Id;
    }

    /// <summary>确保账号持有学生角色（老账号可能从未分配）</summary>
    private async Task EnsureStudentRoleAsync(long userId, DateTime now)
    {
        var hasRole = await _sysUserRoleRepo.AsQueryable()
            .InnerJoin<SysRole>((ur, r) => ur.RoleId == r.Id)
            .Where((ur, r) => ur.UserId == userId && ur.TenantId == CurrentUser.TenantId &&
                               r.RoleCode == AppConstants.Role.Student && r.IsDeleted == false)
            .AnyAsync();
        if (hasRole)
        {
            return;
        }

        var role = await _sysRoleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.RoleCode == AppConstants.Role.Student)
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

    [Route("/api/students/{id:long}")]
    [HttpDelete]
    [OperationLog("Student", "Delete")]
    public async Task<bool> DeleteStudentAsync(long id)
    {
        var entity = await GetOwnedAsync(id);
        var now = DateTime.UtcNow;
        var uid = CurrentUser.UserId;
        var tran = await _studentRepo.AsSugarClient().Ado.UseTranAsync(async () =>
        {
            entity.IsDeleted = true;
            CurrentUser.FillUpdate(entity, uid);
            await _studentRepo.Updateable(entity)
                .UpdateColumns(x => new { x.IsDeleted, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();

            // 级联软删除课程班籍与亲子绑定，防止课程学员数与家长孩子数虚高
            await _courseStudentRepo.Updateable()
                .SetColumns(x => new CourseStudent { IsDeleted = true, Status = (int)CommonStatus.Disabled, UpdatedTime = now, UpdatedUserId = uid })
                .Where(x => x.StudentId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ExecuteCommandAsync();

            await _studentRepo.AsSugarClient().Updateable<ParentStudent>()
                .SetColumns(x => new ParentStudent { IsDeleted = true, Status = (int)CommonStatus.Disabled, UpdatedTime = now, UpdatedUserId = uid })
                .Where(x => x.StudentId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ExecuteCommandAsync();
        });
        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("删除学生失败");
        }
        return true;
    }

    /// <summary>学生档案绑定微信（doc 23）</summary>
    [Route("/api/students/{id:long}/bind-wechat")]
    [HttpPost]
    public async Task<bool> BindWechatCodeAsync(long id, [FromBody] BindWechatInput input)
    {
        var session = await _weChat.Code2SessionAsync(input.Code);
        await BindWechatAsync(id, session.OpenId, session.UnionId);
        return true;
    }

    [NonAction]
    public async Task BindWechatAsync(long id, string openId, string? unionId)
    {
        var entity = await GetOwnedAsync(id);

        var owner = await _sysUserRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.OpenId == openId && x.IsDeleted == false)
            .FirstAsync();

        if (owner is null)
        {
            owner = new SysUser
            {
                TenantId = CurrentUser.TenantId,
                OpenId = openId,
                UnionId = unionId,
                Nickname = entity.RealName,
                UserType = (int)UserType.Student,
                Status = (int)CommonStatus.Enabled,
                CreatedTime = DateTime.UtcNow
            };
            owner.Id = await _sysUserRepo.Insertable(owner).ExecuteReturnBigIdentityAsync();
            await EnsureStudentRoleAsync(owner.Id, DateTime.UtcNow);
        }
        else
        {
            if (owner.UserType != (int)UserType.Student)
            {
                throw BusinessException.Param("该微信已绑定非学生账号，无法绑定到此学生");
            }
            var boundToOther = await _studentRepo.AsQueryable()
                .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                               x.UserId == owner.Id && x.Id != entity.Id);
            if (boundToOther)
            {
                throw BusinessException.Param("该微信已绑定其他学生");
            }
            await EnsureStudentRoleAsync(owner.Id, DateTime.UtcNow);
        }

        entity.UserId = owner.Id;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);
        await _studentRepo.Updateable(entity)
            .UpdateColumns(x => new { x.UserId, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();
    }

    /// <summary>学生历史考勤（doc 23）</summary>
    [Route("/api/students/{id:long}/attendance")]
    [HttpGet]
    public async Task<PagedResult<StudentHistoryDto>> GetAttendanceAsync(long id, [FromQuery] PagedRequest query)
    {
        await _dataScope.RequireStudentReadAccessAsync(id);

        RefAsync<int> total = 0;

        var items = await _attendanceRepo.AsQueryable()
            .InnerJoin<Schedule>((a, s) => a.ScheduleId == s.Id)
            .InnerJoin<Course>((a, s, c) => s.CourseId == c.Id)
            .Where((a, s, c) => a.StudentId == id && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
            .OrderByDescending((a, s, c) => s.StartTime)
            .Select((a, s, c) => new StudentHistoryDto
            {
                BusinessId = a.Id,
                Title = c.CourseName,
                Status = a.Status,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                Time = a.SignInTime ?? s.StartTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<StudentHistoryDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>学生作业记录（doc 23）</summary>
    [Route("/api/students/{id:long}/homework")]
    [HttpGet]
    public async Task<PagedResult<StudentHistoryDto>> GetHomeworkAsync(long id, [FromQuery] PagedRequest query)
    {
        await _dataScope.RequireStudentReadAccessAsync(id);

        RefAsync<int> total = 0;

        var items = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.StudentId == id && hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
            .OrderByDescending((hs, h) => h.CreatedTime)
            .Select((hs, h) => new StudentHistoryDto
            {
                BusinessId = h.Id,
                Title = h.Title,
                Status = hs.Status,
                StartTime = hs.CreatedTime,
                Time = hs.Deadline ?? h.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<StudentHistoryDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>学生学习记录（doc 23）</summary>
    [Route("/api/students/{id:long}/study-records")]
    [HttpGet]
    public async Task<PagedResult<StudyHistoryDto>> GetStudyRecordsAsync(long id, [FromQuery] PagedRequest query)
    {
        await _dataScope.RequireStudentReadAccessAsync(id);

        RefAsync<int> total = 0;

        var items = await _studyRecordRepo.AsQueryable()
            .InnerJoin<Teacher>((sr, t) => sr.TeacherId == t.Id)
            .Where((sr, t) => sr.StudentId == id && sr.TenantId == CurrentUser.TenantId && sr.IsDeleted == false)
            .OrderByDescending((sr, t) => sr.CreatedTime)
            .Select((sr, t) => new StudyHistoryDto
            {
                Id = sr.Id,
                StudentId = sr.StudentId,
                Summary = sr.Summary,
                Performance = sr.Performance,
                Weakness = sr.Weakness,
                NextPlan = sr.NextPlan,
                Rating = sr.Rating,
                TeacherName = t.RealName,
                CreatedTime = sr.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<StudyHistoryDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>获取学生列表（下拉场景）</summary>
    [Route("/api/students/options")]
    [HttpGet]
    public async Task<List<StudentSimpleDto>> GetSimpleListAsync([FromQuery] string? keyword)
    {
        var stmt = _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
            .WhereIF(!string.IsNullOrWhiteSpace(keyword), x => x.RealName.Contains(keyword!));

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher)
            && !CurrentUser.IsAdmin
            && CurrentUser.GetTeacherId().HasValue)
        {
            var teacherId = CurrentUser.GetTeacherId()!.Value;
            var coCourseIds = await _studentRepo.AsSugarClient().Queryable<CourseTeacher>()
                .Where(ct => ct.TenantId == CurrentUser.TenantId && ct.TeacherId == teacherId && ct.IsDeleted == false)
                .Select(ct => ct.CourseId)
                .Distinct()
                .ToListAsync();

            // 同列表口径：主讲/副讲花名册 ∨ 课次 ∨ 我录入的
            stmt = stmt.Where(x => x.CreatedUserId == CurrentUser.UserId
                || SqlFunc.Subqueryable<CourseStudent>()
                    .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
                    .Where((cs, c) => cs.StudentId == x.Id && cs.IsDeleted == false && c.IsDeleted == false &&
                        (c.TeacherId == teacherId || coCourseIds.Contains(c.Id)))
                    .Any()
                || SqlFunc.Subqueryable<ScheduleStudent>()
                    .InnerJoin<Schedule>((ss, sc) => ss.ScheduleId == sc.Id)
                    .Where((ss, sc) => ss.StudentId == x.Id && sc.TeacherId == teacherId &&
                        ss.IsDeleted == false && sc.IsDeleted == false)
                    .Any());
        }
        else if (!CurrentUser.IsAdmin)
        {
            // 严格隔离学生与家长，防止通过 /api/students/options 越权拉取全租户学员名单
            if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                if (childIds.Count == 0)
                {
                    return [];
                }
                stmt = stmt.Where(x => childIds.Contains(x.Id));
            }
            else
            {
                var selfId = await _dataScope.RequireStudentIdAsync();
                stmt = stmt.Where(x => x.Id == selfId);
            }
        }

        return await stmt
            .OrderBy(x => x.RealName)
            .Select(x => new StudentSimpleDto
            {
                Id = x.Id,
                StudentNo = x.StudentNo,
                RealName = x.RealName,
                Gender = x.Gender
            })
            .ToListAsync();
    }

    /// <summary>资源归属校验（doc 38）</summary>
    [NonAction]
    public async Task<Student> GetOwnedAsync(long id)
    {
        var entity = await _studentRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        if (entity is null)
        {
            throw BusinessException.NotFound();
        }

        // 同列表数据权限：任课学生或自己录入的学生可访问；兼有管理员身份（种子账号）放行
        if (CurrentUser.IsInRole(AppConstants.Role.Teacher)
            && !CurrentUser.IsSuperAdmin
            && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            var belongs = await _dataScope.StudentBelongsToTeacherAsync(id, CurrentUser.RequireTeacherId());
            var created = await _studentRepo.AsQueryable()
                .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.CreatedUserId == CurrentUser.UserId && x.IsDeleted == false)
                .AnyAsync();
            if (!belongs && !created)
            {
                throw BusinessException.Forbidden("无权访问该学生");
            }
        }

        return entity;
    }

    private async Task<string> GenerateStudentNoAsync()
    {
        var max = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId)
            .MaxAsync(x => x.StudentNo);

        var sequence = 1;
        if (!string.IsNullOrEmpty(max) && max.StartsWith("S") && int.TryParse(max[1..], out var parsed))
        {
            sequence = parsed + 1;
        }

        return $"S{sequence:000000}";
    }
    
    [Route("/api/students/{id:long}/courses")]
    [HttpGet]
    public async Task<List<StudentCourseDto>> GetCoursesAsync(long id)
    {
        var detail = await GetAsync(id);
        return detail.Courses;
    }

    [Route("/api/student/dashboard")]
    [HttpGet]
    public Task<StudentDashboardDto> GetStudentDashboardAsync()
        => _statisticsService.GetStudentDashboardAsync();

    [Route("/api/parent/dashboard")]
    [HttpGet]
    public Task<ParentDashboardDto> GetParentDashboardAsync([FromQuery] long? studentId)
        => _statisticsService.GetParentDashboardAsync(studentId);

    [Route("/api/parent/homeworks")]
    [HttpGet]
    public Task<PagedResult<HomeHomeworkDto>> GetParentHomeworksAsync(
        [FromQuery] long? studentId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
        => _statisticsService.GetParentHomeworksAsync(studentId, page, pageSize);

}
