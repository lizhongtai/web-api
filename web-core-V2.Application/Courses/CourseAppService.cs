using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Courses.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Courses;

/// <summary>课程服务（doc 23）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class CourseAppService : ICourseAppService, IDynamicApiController, IScoped
{
    private readonly ISqlSugarClient _sqlSugarClient;
    private readonly IRepository<Course> _courseRepo;
    private readonly IRepository<CourseStudent> _courseStudentRepo;
    private readonly IRepository<StudentCourseAccount> _studentCourseAccountRepo;
    private readonly IRepository<Teacher> _teacherRepo;
    private readonly IMessageWriter? _messageWriter;

    public CourseAppService(
        ISqlSugarClient sqlSugarClient,
        IRepository<Course> courseRepo,
        IRepository<CourseStudent> courseStudentRepo,
        IRepository<StudentCourseAccount> studentCourseAccountRepo,
        IRepository<Teacher> teacherRepo,
        IMessageWriter? messageWriter = null)
    {
        _sqlSugarClient = sqlSugarClient;
        _courseRepo = courseRepo;
        _courseStudentRepo = courseStudentRepo;
        _studentCourseAccountRepo = studentCourseAccountRepo;
        _teacherRepo = teacherRepo;
        _messageWriter = messageWriter;
    }

    [Route("/api/courses")]
    [HttpGet]
    public async Task<PagedResult<CourseListDto>> GetPagedAsync([FromQuery] CourseQueryInput query)
    {
        RefAsync<int> total = 0;

        var stmt = BuildQuery()
            .LeftJoin<Teacher>((c, t) => c.TeacherId == t.Id && t.IsDeleted == false)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                (c, t) => c.CourseName.Contains(query.Keyword!) || c.CourseNo.Contains(query.Keyword!) || (c.Subject != null && c.Subject.Contains(query.Keyword!)))
            .WhereIF(query.Status.HasValue, (c, t) => c.Status == query.Status!.Value)
;

        var filterTeacherIds = ParseLongIds(query.TeacherIds, query.TeacherId);
        if (filterTeacherIds.Count > 0)
        {
            List<long> matchedCourseIds = [];
            try
            {
                matchedCourseIds = await _sqlSugarClient.Queryable<CourseTeacher>()
                    .Where(ct => ct.TenantId == CurrentUser.TenantId
                        && ct.IsDeleted == false
                        && filterTeacherIds.Contains(ct.TeacherId))
                    .Select(ct => ct.CourseId)
                    .Distinct()
                    .ToListAsync();
            }
            catch
            {
                // 兼容尚未建 CRS_COURSE_TEACHER 表时的兜底
            }

            if (matchedCourseIds.Count > 0)
            {
                stmt = stmt.Where((c, t) => filterTeacherIds.Contains(c.TeacherId) || matchedCourseIds.Contains(c.Id));
            }
            else
            {
                stmt = stmt.Where((c, t) => filterTeacherIds.Contains(c.TeacherId));
            }
        }

        var list = await stmt
            .OrderByDescending((c, t) => c.CreatedTime)
            .Select((c, t) => new CourseListDto
            {
                Id = c.Id,
                TeacherId = c.TeacherId,
                TeacherName = t.RealName,
                CourseNo = c.CourseNo,
                CourseName = c.CourseName,
                Subject = c.Subject,
                CourseType = c.CourseType,
                DurationMinutes = c.DurationMinutes,
                Price = c.Price,
                Location = c.Location,
                Status = c.Status,
                StudentCount = SqlFunc.Subqueryable<CourseStudent>()
                    .Where(cs => cs.CourseId == c.Id && cs.IsDeleted == false)
                    .Count(),
                TotalRemainingHours = SqlFunc.IsNull(
                    SqlFunc.Subqueryable<StudentCourseAccount>()
                        .Where(a => a.CourseId == c.Id && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
                        .Sum(a => a.RemainingHours),
                    0m),
                TotalPurchasedHours = SqlFunc.IsNull(
                    SqlFunc.Subqueryable<StudentCourseAccount>()
                        .Where(a => a.CourseId == c.Id && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
                        .Sum(a => a.TotalHours),
                    0m),
                LowHoursStudentCount = SqlFunc.Subqueryable<StudentCourseAccount>()
                    .Where(a => a.CourseId == c.Id && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false && a.RemainingHours <= 3m)
                    .Count(),
                CreatedTime = c.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        await FillCourseTeachersAsync(list);
        await FillCourseStudentsAsync(list);

        return new PagedResult<CourseListDto>
        {
            Items = list,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/courses/options")]
    [HttpGet]
    public async Task<List<CourseSimpleDto>> GetSimpleListAsync()
    {
        var list = await BuildQuery()
            .LeftJoin<Teacher>((c, t) => c.TeacherId == t.Id && t.IsDeleted == false)
            .OrderBy((c, t) => c.CourseName)
            .Select((c, t) => new CourseSimpleDto
            {
                Id = c.Id,
                CourseName = c.CourseName,
                DurationMinutes = c.DurationMinutes,
                TeacherId = c.TeacherId,
                TeacherName = t.RealName,
                Subject = c.Subject,
                CourseType = c.CourseType,
                Location = c.Location
            })
            .ToListAsync();

        if (list.Count == 0) return list;

        // 填充多老师信息
        await FillCourseSimpleTeachersAsync(list);

        // 非管理员/老师（学生/家长）仅返回课程选项，不暴露全班同学花名册
        if (!CurrentUser.IsAdminOrTeacher)
        {
            return list;
        }

        var courseIds = list.Select(x => x.Id).ToList();
        var stuRows = await _courseStudentRepo.AsQueryable()
            .InnerJoin<Student>((cs, s) => cs.StudentId == s.Id)
            .Where((cs, s) => courseIds.Contains(cs.CourseId)
                && cs.TenantId == CurrentUser.TenantId
                && cs.IsDeleted == false
                && s.IsDeleted == false)
            .Select((cs, s) => new
            {
                cs.CourseId,
                StudentId = s.Id,
                s.RealName
            })
            .ToListAsync();

        var map = stuRows
            .GroupBy(x => x.CourseId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => new CourseOptionStudentDto
                {
                    StudentId = x.StudentId,
                    RealName = x.RealName
                }).ToList()
            );

        foreach (var item in list)
        {
            if (map.TryGetValue(item.Id, out var students))
            {
                item.Students = students;
            }
        }

        return list;
    }


    /// <summary>课程统计与课酬账本：支持任意日期区间（含跨月），返回日历每日明细、学员课时与金额汇总、课程营收分布</summary>
    [Route("/api/courses/statistics")]
    [HttpGet]
    public async Task<CourseStatisticsDto> GetStatisticsAsync([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] long? teacherId = null, [FromQuery] string? teacherIds = null)
    {
        var todayCst = DateTime.UtcNow.AddHours(8).Date;
        var fromDate = from.HasValue ? ToChinaDate(from.Value) : new DateTime(todayCst.Year, todayCst.Month, 1);
        var toDate = to.HasValue ? ToChinaDate(to.Value) : new DateTime(fromDate.Year, fromDate.Month, DateTime.DaysInMonth(fromDate.Year, fromDate.Month));
        if (toDate < fromDate)
        {
            (fromDate, toDate) = (toDate, fromDate);
        }

        // 限制单次最大跨度 180 天，防止恶意拉全表
        if ((toDate - fromDate).TotalDays > 180)
        {
            toDate = fromDate.AddDays(180);
        }

        var startUtc = DateTime.SpecifyKind(fromDate.AddHours(-8), DateTimeKind.Utc);
        var endUtc = DateTime.SpecifyKind(toDate.AddDays(1).AddHours(-8), DateTimeKind.Utc);

        var schedQuery = _sqlSugarClient.Queryable<Schedule>()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id && c.IsDeleted == false)
            .LeftJoin<Teacher>((s, c, t) => s.TeacherId == t.Id && t.IsDeleted == false)
            .Where((s, c, t) => s.TenantId == CurrentUser.TenantId
                && s.IsDeleted == false
                && s.StartTime >= startUtc
                && s.StartTime < endUtc);

        if (!CurrentUser.IsAdmin)
        {
            var selfTeacherId = CurrentUser.RequireTeacherId();
            schedQuery = schedQuery.Where((s, c, t) => s.TeacherId == selfTeacherId);
        }
        else
        {
            var filterTeacherIds = ParseLongIds(teacherIds, teacherId);
            if (filterTeacherIds.Count > 0)
            {
                schedQuery = schedQuery.Where((s, c, t) => filterTeacherIds.Contains(s.TeacherId));
            }
        }

        var schedRows = await schedQuery
            .OrderBy((s, c, t) => s.StartTime)
            .Select((s, c, t) => new
            {
                ScheduleId = s.Id,
                s.CourseId,
                c.CourseName,
                s.TeacherId,
                TeacherName = t.RealName,
                TeacherGender = t.Gender,
                c.Price,
                c.DurationMinutes,
                s.StartTime,
                s.EndTime,
                s.Status
            })
            .ToListAsync();

        var dto = new CourseStatisticsDto
        {
            From = fromDate.ToString("yyyy-MM-dd"),
            To = toDate.ToString("yyyy-MM-dd")
        };

        if (schedRows.Count == 0)
        {
            return dto;
        }

        var scheduleIds = schedRows.Select(x => x.ScheduleId).ToList();
        var stuRows = await _sqlSugarClient.Queryable<ScheduleStudent>()
            .InnerJoin<Student>((ss, st) => ss.StudentId == st.Id && st.IsDeleted == false)
            .LeftJoin<SysUser>((ss, st, u) => st.UserId == u.Id && u.IsDeleted == false)
            .Where((ss, st, u) => scheduleIds.Contains(ss.ScheduleId)
                && ss.TenantId == CurrentUser.TenantId
                && ss.IsDeleted == false)
            .Select((ss, st, u) => new
            {
                ss.ScheduleId,
                ss.StudentId,
                st.StudentNo,
                st.RealName,
                st.Gender,
                AvatarUrl = u.AvatarUrl,
                st.Grade,
                st.SchoolName,
                st.Mobile,
                ss.Status
            })
            .ToListAsync();

        var stuBySchedule = stuRows
            .GroupBy(x => x.ScheduleId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var studentIds = stuRows.Select(x => x.StudentId).Distinct().ToList();
        var remainMap = new Dictionary<long, decimal>();
        if (studentIds.Count > 0)
        {
            var accRows = await _studentCourseAccountRepo.AsQueryable()
                .Where(a => studentIds.Contains(a.StudentId)
                    && a.TenantId == CurrentUser.TenantId
                    && a.IsDeleted == false)
                .Select(a => new { a.StudentId, a.RemainingHours })
                .ToListAsync();

            remainMap = accRows
                .GroupBy(x => x.StudentId)
                .ToDictionary(g => g.Key, g => Math.Round(g.Sum(x => x.RemainingHours), 1));
        }

        var dayMap = new Dictionary<string, CourseStatDayDto>();
        var stuMap = new Dictionary<long, CourseStatStudentDto>();
        var stuCourseSet = new Dictionary<long, HashSet<string>>();
        var crsMap = new Dictionary<long, CourseStatCourseDto>();
        var crsStuSet = new Dictionary<long, HashSet<long>>();

        int totalStudentSlots = 0;
        int attendedSlots = 0;

        foreach (var row in schedRows)
        {
            // 已调走的原课次（Rescheduled=5）已在新日期生成新课次，不重复计入日历与统计
            if (row.Status == (int)ScheduleStatus.Rescheduled)
            {
                continue;
            }

            if (row.Status == (int)ScheduleStatus.Cancelled || row.Status == (int)ScheduleStatus.Leave)
            {
                dto.CancelledLessons++;
                continue;
            }

            var cstStart = row.StartTime.AddHours(8);
            var cstEnd = row.EndTime.AddHours(8);
            var dateKey = cstStart.ToString("yyyy-MM-dd");

            // 业务规则：1 课时 = 1 节课（不按分钟/小时折算）
            const decimal lessonHours = 1m;

            var participants = stuBySchedule.TryGetValue(row.ScheduleId, out var pList) ? pList : [];
            // Status != 2 (非请假) 计入正常上课与计费
            var billableStus = participants.Where(p => p.Status != 2).ToList();
            var billCount = billableStus.Count > 0 ? billableStus.Count : (participants.Count > 0 ? 0 : 1);

            var lessonAmount = Math.Round(lessonHours * row.Price * billCount, 2);
            var isCompleted = row.Status == 3;

            dto.TotalLessons++;
            dto.TotalHours += lessonHours;
            if (isCompleted)
            {
                dto.CompletedLessons++;
                dto.CompletedHours += lessonHours;
                dto.CompletedAmount += lessonAmount;
            }
            else
            {
                dto.UpcomingLessons++;
                dto.UpcomingHours += lessonHours;
                dto.EstimatedAmount += lessonAmount;
            }

            if (participants.Count > 0)
            {
                totalStudentSlots += participants.Count;
                attendedSlots += billableStus.Count;
            }

            if (!dayMap.TryGetValue(dateKey, out var dayDto))
            {
                dayDto = new CourseStatDayDto { Date = dateKey };
                dayMap[dateKey] = dayDto;
            }
            dayDto.LessonCount++;
            if (isCompleted) dayDto.CompletedCount++;
            dayDto.Hours = Math.Round(dayDto.Hours + lessonHours, 2);
            dayDto.Amount = Math.Round(dayDto.Amount + lessonAmount, 2);
            dayDto.Lessons.Add(new CourseStatDayLessonDto
            {
                ScheduleId = row.ScheduleId,
                CourseId = row.CourseId,
                CourseName = row.CourseName,
                TeacherId = row.TeacherId,
                TeacherName = row.TeacherName,
                TeacherGender = row.TeacherGender,
                StartTime = cstStart.ToString("HH:mm"),
                EndTime = cstEnd.ToString("HH:mm"),
                Status = row.Status,
                Hours = lessonHours,
                UnitPrice = row.Price,
                Amount = lessonAmount,
                StudentCount = participants.Count,
                StudentNames = participants.Select(p => p.RealName).ToList()
            });

            if (!crsMap.TryGetValue(row.CourseId, out var cDto))
            {
                cDto = new CourseStatCourseDto
                {
                    CourseId = row.CourseId,
                    CourseName = row.CourseName,
                    TeacherId = row.TeacherId,
                    TeacherName = row.TeacherName,
                    UnitPrice = row.Price
                };
                crsMap[row.CourseId] = cDto;
                crsStuSet[row.CourseId] = [];
            }
            cDto.LessonCount++;
            cDto.Hours = Math.Round(cDto.Hours + lessonHours, 2);
            if (isCompleted) cDto.Amount = Math.Round(cDto.Amount + lessonAmount, 2);

            foreach (var stu in billableStus)
            {
                crsStuSet[row.CourseId].Add(stu.StudentId);
                if (!stuMap.TryGetValue(stu.StudentId, out var sDto))
                {
                    var rem = remainMap.TryGetValue(stu.StudentId, out var rVal) ? rVal : 0m;
                    sDto = new CourseStatStudentDto
                    {
                        StudentId = stu.StudentId,
                        StudentNo = stu.StudentNo,
                        RealName = stu.RealName,
                        Gender = stu.Gender,
                        AvatarUrl = stu.AvatarUrl,
                        Grade = stu.Grade,
                        SchoolName = stu.SchoolName,
                        Mobile = stu.Mobile,
                        RemainingHours = rem,
                        LowHours = rem <= 3m
                    };
                    stuMap[stu.StudentId] = sDto;
                    stuCourseSet[stu.StudentId] = [];
                }
                stuCourseSet[stu.StudentId].Add(row.CourseName);
                sDto.LessonCount++;
                sDto.Hours = Math.Round(sDto.Hours + lessonHours, 2);
                var stuAmt = Math.Round(lessonHours * row.Price, 2);
                if (isCompleted)
                {
                    sDto.CompletedCount++;
                    sDto.Amount = Math.Round(sDto.Amount + stuAmt, 2);
                }
                else
                {
                    sDto.EstimatedAmount = Math.Round(sDto.EstimatedAmount + stuAmt, 2);
                }
            }
        }

        dto.TotalHours = Math.Round(dto.TotalHours, 2);
        dto.CompletedHours = Math.Round(dto.CompletedHours, 2);
        dto.UpcomingHours = Math.Round(dto.UpcomingHours, 2);
        dto.CompletedAmount = Math.Round(dto.CompletedAmount, 2);
        dto.EstimatedAmount = Math.Round(dto.EstimatedAmount, 2);
        dto.TeachingDays = dayMap.Count;
        dto.AvgUnitPrice = dto.CompletedHours > 0 ? Math.Round(dto.CompletedAmount / dto.CompletedHours, 1) : 0m;
        dto.AttendanceRate = totalStudentSlots > 0 ? (int)Math.Round(attendedSlots * 100.0 / totalStudentSlots) : 100;

        foreach (var kv in stuMap)
        {
            kv.Value.CourseNames = stuCourseSet[kv.Key].ToList();
        }
        foreach (var kv in crsMap)
        {
            kv.Value.StudentCount = crsStuSet[kv.Key].Count;
        }

        dto.Days = dayMap.Values.OrderBy(x => x.Date).ToList();
        dto.Students = stuMap.Values.OrderByDescending(x => x.Amount).ThenByDescending(x => x.Hours).ToList();
        dto.Courses = crsMap.Values.OrderByDescending(x => x.Amount).ThenByDescending(x => x.Hours).ToList();
        dto.LowHoursStudentCount = dto.Students.Count(x => x.LowHours);

        return dto;
    }

    [Route("/api/courses/{id:long}")]
    [HttpGet]
    public async Task<CourseDetailDto> GetAsync(long id)
    {
        var course = await GetOwnedAsync(id);
        var detail = course.Adapt<CourseDetailDto>();

        if (course.TeacherId > 0)
        {
            detail.TeacherName = await _teacherRepo.AsQueryable()
                .Where(t => t.Id == course.TeacherId && t.TenantId == CurrentUser.TenantId && t.IsDeleted == false)
                .Select(t => t.RealName)
                .FirstAsync();
        }

        await FillCourseTeachersAsync([detail]);
        await FillCourseStudentsAsync([detail]);

        return detail;
    }

    [Route("/api/courses")]
    [HttpPost]
    [OperationLog("Course", "Create")]
    public async Task<long> CreateAsync([FromBody] CourseInput input)
    {
        var teacherIds = await ResolveCourseTeacherIdsAsync(input.TeacherIds, input.TeacherId, fallbackTeacherId: null);

        if (string.IsNullOrWhiteSpace(input.CourseNo))
        {
            input.CourseNo = await GenerateCourseNoAsync();
        }

        var entity = input.Adapt<Course>();
        entity.TeacherId = teacherIds[0];
        entity.Status = input.Status;
        CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

        var id = 0L;
        var tran = await _sqlSugarClient.Ado.UseTranAsync(async () =>
        {
            id = await _courseRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();
            await SyncCourseTeachersAsync(id, teacherIds);
        });
        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("创建课程失败");
        }
        return id;
    }

    [Route("/api/courses/{id:long}")]
    [HttpPut]
    [OperationLog("Course", "Update")]
    public async Task<long> UpdateCourseAsync(long id, [FromBody] CourseInput input)
    {
        var entity = await GetOwnedAsync(id);
        var existingTeacherId = entity.TeacherId;

        // 仅当管理员显式传入了非空 TeacherIds 或有效的 TeacherId 时才变更授课老师列表；
        // 普通老师编辑或管理员未传老师列表时，保持原有主讲+副老师不变，防止误清空全部副老师。
        var hasExplicitTeachers = CurrentUser.IsAdmin &&
            ((input.TeacherIds is not null && input.TeacherIds.Any(x => x > 0)) ||
             (input.TeacherId.HasValue && input.TeacherId.Value > 0));

        List<long>? teacherIds = null;
        if (hasExplicitTeachers)
        {
            teacherIds = await ResolveCourseTeacherIdsAsync(input.TeacherIds, input.TeacherId, fallbackTeacherId: existingTeacherId);
        }

        input.Adapt(entity);
        entity.TeacherId = teacherIds is not null ? teacherIds[0] : existingTeacherId;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        var tran = await _sqlSugarClient.Ado.UseTranAsync(async () =>
        {
            await _courseRepo.Updateable(entity).ExecuteCommandAsync();
            if (teacherIds is not null)
            {
                await SyncCourseTeachersAsync(id, teacherIds);
            }
            if (input.StudentHours is { Count: > 0 })
            {
                await SyncCourseStudentHoursAsync(id, input.StudentHours);
            }
        });
        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("更新课程失败");
        }
        return id;
    }

    [Route("/api/courses/{id:long}")]
    [HttpDelete]
    [OperationLog("Course", "Delete")]
    public async Task<bool> DeleteCourseAsync(long id)
    {
        var entity = await GetOwnedAsync(id);
        var now = DateTime.UtcNow;
        var uid = CurrentUser.UserId;
        var tran = await _sqlSugarClient.Ado.UseTranAsync(async () =>
        {
            entity.IsDeleted = true;
            CurrentUser.FillUpdate(entity, uid);
            await _courseRepo.Updateable(entity)
                .UpdateColumns(x => new { x.IsDeleted, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();

            // 级联软删除课程学员关联与多老师关联，防止统计虚高
            await _courseStudentRepo.Updateable()
                .SetColumns(x => new CourseStudent { IsDeleted = true, Status = (int)CommonStatus.Disabled, UpdatedTime = now, UpdatedUserId = uid })
                .Where(x => x.CourseId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ExecuteCommandAsync();

            await _sqlSugarClient.Updateable<CourseTeacher>()
                .SetColumns(x => new CourseTeacher { IsDeleted = true, UpdatedTime = now, UpdatedUserId = uid })
                .Where(x => x.CourseId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ExecuteCommandAsync();
        });
        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("删除课程失败");
        }
        return true;
    }

    [Route("/api/courses/{id:long}/students")]
    [HttpPost]
    [OperationLog("Course", "AddStudent")]
    public async Task<bool> AddStudentCourseAsync(long id, [FromBody] CourseStudentInput input)
    {
        var course = await GetOwnedAsync(id);

        var studentExists = await _sqlSugarClient.Queryable<Student>()
            .AnyAsync(s => s.Id == input.StudentId && s.TenantId == CurrentUser.TenantId && s.IsDeleted == false);
        if (!studentExists)
        {
            throw BusinessException.NotFound("学生不存在或不属于当前机构");
        }

        var exists = await _courseStudentRepo.AsQueryable()
            .AnyAsync(x => x.CourseId == id && x.StudentId == input.StudentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        if (exists)
        {
            throw new BusinessException(ErrorCode.AlreadyExists, "该学生已在课程中");
        }

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            var relation = new CourseStudent
            {
                CourseId = id,
                StudentId = input.StudentId,
                StartDate = input.StartDate ?? DateTime.UtcNow.Date,
                Status = (int)CommonStatus.Enabled,
                Remark = input.Remark
            };
            CurrentUser.FillCreate(relation, CurrentUser.TenantId, CurrentUser.UserId);
            await _courseStudentRepo.Insertable(relation).ExecuteCommandAsync();

            if (input.OpenAccount && input.TotalHours > 0)
            {
                // 若退课前已存在该学生的课程课时账户，则在原账户上追加充值并启用，严禁重复创建账户导致课时翻倍与扣错账
                var existingAccount = await _studentCourseAccountRepo.AsQueryable()
                    .Where(a => a.StudentId == input.StudentId && a.CourseId == id && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
                    .OrderBy(a => a.Id)
                    .FirstAsync();

                if (existingAccount is not null)
                {
                    existingAccount.TotalHours += input.TotalHours;
                    existingAccount.RemainingHours += input.TotalHours;
                    existingAccount.Status = (int)CommonStatus.Enabled;
                    CurrentUser.FillUpdate(existingAccount, CurrentUser.UserId);
                    await _studentCourseAccountRepo.Updateable(existingAccount)
                        .UpdateColumns(a => new { a.TotalHours, a.RemainingHours, a.Status, a.UpdatedTime, a.UpdatedUserId })
                        .ExecuteCommandAsync();
                }
                else
                {
                    var account = new StudentCourseAccount
                    {
                        StudentId = input.StudentId,
                        CourseId = id,
                        TotalHours = input.TotalHours,
                        UsedHours = 0,
                        FrozenHours = 0,
                        RemainingHours = input.TotalHours,
                        Status = (int)CommonStatus.Enabled
                    };
                    CurrentUser.FillCreate(account, CurrentUser.TenantId, CurrentUser.UserId);
                    await _studentCourseAccountRepo.Insertable(account).ExecuteCommandAsync();
                }
            }
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        if (_messageWriter is not null)
        {
            var hoursNote = input.OpenAccount && input.TotalHours > 0 ? $"（已开通 {input.TotalHours:0.#} 课时）" : "";
            var title = "新课程通知";
            var content = $"已加入新课程「{course.CourseName}」{hoursNote}，后续排课与课堂动态将及时通知您";
            await _messageWriter.SendToStudentAsync(
                CurrentUser.TenantId, input.StudentId, MessageType.ScheduleChange, title, content, RelatedType.None, course.Id);
            await _messageWriter.SendToParentsOfStudentsAsync(
                CurrentUser.TenantId, [input.StudentId], MessageType.ScheduleChange, title, content, RelatedType.None, course.Id);
        }
        return true;
    }

    [Route("/api/courses/{id:long}/students/{studentId:long}")]
    [HttpDelete]
    [OperationLog("Course", "RemoveStudent")]
    public async Task<bool> RemoveStudentCourseAsync(long id, long studentId)
    {
        await GetOwnedAsync(id);

        var relation = await _courseStudentRepo.AsQueryable()
            .Where(x => x.CourseId == id && x.StudentId == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("该学生不在课程中");

        relation.EndDate = DateTime.UtcNow;
        relation.Status = (int)CommonStatus.Disabled;
        relation.IsDeleted = true;
        CurrentUser.FillUpdate(relation, CurrentUser.UserId);

        await _courseStudentRepo.Updateable(relation).ExecuteCommandAsync();
        return true;
    }

    [NonAction]
    public async Task<Course> GetOwnedAsync(long id)
    {
        var entity = await _courseRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("课程不存在");

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsAdmin)
        {
            var teacherId = CurrentUser.GetTeacherId();
            var isPrimary = teacherId.HasValue && entity.TeacherId == teacherId.Value;
            var isCoTeacher = !isPrimary && teacherId.HasValue && await _sqlSugarClient.Queryable<CourseTeacher>()
                .AnyAsync(ct => ct.CourseId == entity.Id &&
                                ct.TeacherId == teacherId.Value &&
                                ct.TenantId == CurrentUser.TenantId &&
                                ct.IsDeleted == false);
            if (!isPrimary && !isCoTeacher)
            {
                throw BusinessException.Forbidden("无权访问该课程");
            }
        }
        else if (!CurrentUser.IsAdminOrTeacher)
        {
            throw BusinessException.Forbidden("无权访问该课程");
        }

        return entity;
    }

    private ISugarQueryable<Course> BuildQuery()
    {
        var stmt = _courseRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsAdmin)
        {
            var teacherId = CurrentUser.GetTeacherId();
            stmt = stmt.Where(x => x.TeacherId == teacherId ||
                SqlFunc.Subqueryable<CourseTeacher>()
                    .Where(ct => ct.CourseId == x.Id && ct.TeacherId == teacherId && ct.IsDeleted == false)
                    .Any());
        }
        else if (!CurrentUser.IsAdmin)
        {
            // 学生/家长仅可查询本人或名下孩子已报读的课程
            if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var uid = CurrentUser.UserId;
                var tid = CurrentUser.TenantId;
                stmt = stmt.Where(x => SqlFunc.Subqueryable<CourseStudent>()
                    .InnerJoin<ParentStudent>((cs, ps) => cs.StudentId == ps.StudentId)
                    .InnerJoin<Parent>((cs, ps, p) => ps.ParentId == p.Id)
                    .Where((cs, ps, p) => cs.CourseId == x.Id && cs.TenantId == tid && cs.IsDeleted == false &&
                                          ps.TenantId == tid && ps.IsDeleted == false && ps.Status == (int)CommonStatus.Enabled &&
                                          p.UserId == uid && p.TenantId == tid && p.IsDeleted == false)
                    .Any());
            }
            else
            {
                var uid = CurrentUser.UserId;
                var tid = CurrentUser.TenantId;
                var stuId = CurrentUser.StudentId;
                stmt = stmt.Where(x => SqlFunc.Subqueryable<CourseStudent>()
                    .InnerJoin<Student>((cs, s) => cs.StudentId == s.Id)
                    .Where((cs, s) => cs.CourseId == x.Id && cs.TenantId == tid && cs.IsDeleted == false &&
                                      s.TenantId == tid && s.IsDeleted == false &&
                                      (stuId.HasValue ? s.Id == stuId.Value : s.UserId == uid))
                    .Any());
            }
        }

        return stmt;
    }

    /// <summary>
    /// 解析课程授课老师：
    /// - 管理员（SuperAdmin / TenantAdmin）：允许指定或改绑任意本租户有效老师；未传时新建回退自身教师身份，编辑保留原老师。
    /// - 普通老师：始终绑定本人，防止越权建课或转出课程。
    /// </summary>
    private async Task<long> ResolveCourseTeacherIdAsync(long? requestedTeacherId, long? fallbackTeacherId)
    {
        if (CurrentUser.IsAdmin)
        {
            if (requestedTeacherId.HasValue && requestedTeacherId.Value > 0)
            {
                var exists = await _teacherRepo.AsQueryable()
                    .AnyAsync(t => t.Id == requestedTeacherId.Value
                                && t.TenantId == CurrentUser.TenantId
                                && t.IsDeleted == false);
                if (!exists)
                {
                    throw BusinessException.NotFound("指定的授课老师不存在");
                }
                return requestedTeacherId.Value;
            }

            if (fallbackTeacherId.HasValue && fallbackTeacherId.Value > 0)
            {
                return fallbackTeacherId.Value;
            }

            var selfTeacherId = CurrentUser.GetTeacherId();
            if (selfTeacherId.HasValue && selfTeacherId.Value > 0)
            {
                return selfTeacherId.Value;
            }

            throw BusinessException.Param("请选择授课老师");
        }

        return CurrentUser.RequireTeacherId();
    }

    private static volatile bool _courseTeacherTableReady;

    private void EnsureCourseTeacherTable()
    {
        if (_courseTeacherTableReady) return;
        try
        {
            _sqlSugarClient.CodeFirst.InitTables<CourseTeacher>();
            _courseTeacherTableReady = true;
        }
        catch
        {
            // 若数据库权限限制 DDL，则依赖手工执行 sql/CRS_COURSE_TEACHER.sql
        }
    }

    private async Task<List<long>> ResolveCourseTeacherIdsAsync(List<long>? requestedTeacherIds, long? requestedTeacherId, long? fallbackTeacherId)
    {
        if (!CurrentUser.IsAdmin)
        {
            return [CurrentUser.RequireTeacherId()];
        }

        var ids = (requestedTeacherIds ?? [])
            .Where(x => x > 0)
            .Distinct()
            .ToList();

        if (ids.Count == 0 && requestedTeacherId.HasValue && requestedTeacherId.Value > 0)
        {
            ids.Add(requestedTeacherId.Value);
        }

        if (ids.Count == 0)
        {
            var single = await ResolveCourseTeacherIdAsync(requestedTeacherId, fallbackTeacherId);
            return [single];
        }

        var validIds = await _teacherRepo.AsQueryable()
            .Where(t => ids.Contains(t.Id) && t.TenantId == CurrentUser.TenantId && t.IsDeleted == false)
            .Select(t => t.Id)
            .ToListAsync();

        var orderedValid = ids.Where(id => validIds.Contains(id)).ToList();
        if (orderedValid.Count == 0)
        {
            throw BusinessException.NotFound("指定的授课老师不存在");
        }
        return orderedValid;
    }

    private async Task SyncCourseTeachersAsync(long courseId, List<long> teacherIds)
    {
        EnsureCourseTeacherTable();
        var existing = await _sqlSugarClient.Queryable<CourseTeacher>()
            .Where(ct => ct.CourseId == courseId && ct.TenantId == CurrentUser.TenantId && ct.IsDeleted == false)
            .ToListAsync();

        var keepSet = teacherIds.ToHashSet();
        var toRemove = existing.Where(x => !keepSet.Contains(x.TeacherId)).ToList();
        foreach (var rem in toRemove)
        {
            rem.IsDeleted = true;
            CurrentUser.FillUpdate(rem, CurrentUser.UserId);
        }
        if (toRemove.Count > 0)
        {
            await _sqlSugarClient.Updateable(toRemove)
                .UpdateColumns(x => new { x.IsDeleted, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
        }

        var existingMap = existing.Where(x => keepSet.Contains(x.TeacherId)).ToDictionary(x => x.TeacherId);
        var toInsert = new List<CourseTeacher>();
        var toUpdate = new List<CourseTeacher>();

        for (int i = 0; i < teacherIds.Count; i++)
        {
            var tid = teacherIds[i];
            var isPrimary = i == 0;
            if (existingMap.TryGetValue(tid, out var cur))
            {
                if (cur.IsPrimary != isPrimary)
                {
                    cur.IsPrimary = isPrimary;
                    CurrentUser.FillUpdate(cur, CurrentUser.UserId);
                    toUpdate.Add(cur);
                }
            }
            else
            {
                var row = new CourseTeacher
                {
                    CourseId = courseId,
                    TeacherId = tid,
                    IsPrimary = isPrimary
                };
                CurrentUser.FillCreate(row, CurrentUser.TenantId, CurrentUser.UserId);
                toInsert.Add(row);
            }
        }

        if (toUpdate.Count > 0)
        {
            await _sqlSugarClient.Updateable(toUpdate)
                .UpdateColumns(x => new { x.IsPrimary, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
        }
        if (toInsert.Count > 0)
        {
            await _sqlSugarClient.Insertable(toInsert).ExecuteCommandAsync();
        }
    }

    private static DateTime ToChinaDate(DateTime dt)
        => dt.Kind == DateTimeKind.Utc ? dt.AddHours(8).Date : dt.Date;

    private async Task FillCourseSimpleTeachersAsync(List<CourseSimpleDto> list)
    {
        if (list.Count == 0) return;
        EnsureCourseTeacherTable();
        var courseIds = list.Select(x => x.Id).ToList();
        var rows = await _sqlSugarClient.Queryable<CourseTeacher>()
            .InnerJoin<Teacher>((ct, t) => ct.TeacherId == t.Id && t.IsDeleted == false)
            .Where((ct, t) => courseIds.Contains(ct.CourseId) && ct.TenantId == CurrentUser.TenantId && ct.IsDeleted == false)
            .OrderByDescending((ct, t) => ct.IsPrimary)
            .OrderBy((ct, t) => ct.Id)
            .Select((ct, t) => new
            {
                ct.CourseId,
                TeacherId = t.Id,
                t.TeacherNo,
                t.RealName,
                t.Gender,
                t.Mobile,
                ct.IsPrimary
            })
            .ToListAsync();

        var map = rows.GroupBy(x => x.CourseId).ToDictionary(
            g => g.Key,
            g => g.Select(x => new CourseTeacherDto
            {
                TeacherId = x.TeacherId,
                TeacherNo = x.TeacherNo,
                RealName = x.RealName,
                Gender = x.Gender,
                Mobile = x.Mobile,
                IsPrimary = x.IsPrimary
            }).ToList()
        );

        foreach (var item in list)
        {
            if (map.TryGetValue(item.Id, out var ts) && ts.Count > 0)
            {
                item.Teachers = ts;
                item.TeacherName = string.Join("、", ts.Select(x => x.RealName));
            }
            else if (item.TeacherId > 0 && !string.IsNullOrWhiteSpace(item.TeacherName))
            {
                item.Teachers =
                [
                    new CourseTeacherDto
                    {
                        TeacherId = item.TeacherId,
                        RealName = item.TeacherName,
                        IsPrimary = true
                    }
                ];
            }
        }
    }

    private async Task FillCourseTeachersAsync(List<CourseListDto> list)
    {
        if (list.Count == 0) return;
        EnsureCourseTeacherTable();
        var courseIds = list.Select(x => x.Id).ToList();
        var map = new Dictionary<long, List<CourseTeacherDto>>();

        try
        {
            var rows = await _sqlSugarClient.Queryable<CourseTeacher>()
                .InnerJoin<Teacher>((ct, t) => ct.TeacherId == t.Id && t.IsDeleted == false)
                .Where((ct, t) => courseIds.Contains(ct.CourseId) && ct.TenantId == CurrentUser.TenantId && ct.IsDeleted == false)
                .OrderByDescending((ct, t) => ct.IsPrimary)
                .OrderBy((ct, t) => ct.Id)
                .Select((ct, t) => new
                {
                    ct.CourseId,
                    TeacherId = t.Id,
                    t.TeacherNo,
                    t.RealName,
                    t.Gender,
                    t.Mobile,
                    ct.IsPrimary
                })
                .ToListAsync();

            map = rows.GroupBy(x => x.CourseId).ToDictionary(
                g => g.Key,
                g => g.Select(x => new CourseTeacherDto
                {
                    TeacherId = x.TeacherId,
                    TeacherNo = x.TeacherNo,
                    RealName = x.RealName,
                    Gender = x.Gender,
                    Mobile = x.Mobile,
                    IsPrimary = x.IsPrimary
                }).ToList()
            );
        }
        catch
        {
            // 兜底回退到单主讲老师
        }

        // 回退补齐尚未写入关系表的历史课程
        var fallbackTeacherIds = list
            .Where(x => (!map.TryGetValue(x.Id, out var ts) || ts.Count == 0) && x.TeacherId > 0)
            .Select(x => x.TeacherId)
            .Distinct()
            .ToList();

        var fallbackMap = new Dictionary<long, CourseTeacherDto>();
        if (fallbackTeacherIds.Count > 0)
        {
            var fbRows = await _teacherRepo.AsQueryable()
                .Where(t => fallbackTeacherIds.Contains(t.Id) && t.IsDeleted == false)
                .Select(t => new CourseTeacherDto
                {
                    TeacherId = t.Id,
                    TeacherNo = t.TeacherNo,
                    RealName = t.RealName,
                    Gender = t.Gender,
                    Mobile = t.Mobile,
                    IsPrimary = true
                })
                .ToListAsync();
            fallbackMap = fbRows.ToDictionary(x => x.TeacherId);
        }

        foreach (var item in list)
        {
            if (map.TryGetValue(item.Id, out var ts) && ts.Count > 0)
            {
                item.Teachers = ts;
                item.TeacherName = string.Join("、", ts.Select(x => x.RealName));
            }
            else if (item.TeacherId > 0 && fallbackMap.TryGetValue(item.TeacherId, out var fb))
            {
                item.Teachers = [fb];
            }
        }
    }

    /// <summary>批量填充课程列表/详情的在读学员与课时账户摘要（零 N+1 查询）</summary>
    private async Task FillCourseStudentsAsync(List<CourseListDto> list)
    {
        if (list.Count == 0) return;
        var courseIds = list.Select(x => x.Id).Distinct().ToList();

        var enrolledRows = await _courseStudentRepo.AsQueryable()
            .InnerJoin<Student>((cs, s) => cs.StudentId == s.Id && s.TenantId == CurrentUser.TenantId && s.IsDeleted == false)
            .Where((cs, s) => courseIds.Contains(cs.CourseId) && cs.TenantId == CurrentUser.TenantId && cs.IsDeleted == false)
            .OrderBy((cs, s) => cs.CreatedTime)
            .Select((cs, s) => new
            {
                cs.CourseId,
                StudentId = s.Id,
                s.StudentNo,
                s.RealName,
                s.Gender,
                s.Grade,
                s.Mobile,
                cs.Status
            })
            .ToListAsync();

        if (enrolledRows.Count == 0)
        {
            foreach (var item in list) item.Students = [];
            return;
        }

        var accountRows = await _studentCourseAccountRepo.AsQueryable()
            .Where(a => courseIds.Contains(a.CourseId) && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
            .Select(a => new { a.CourseId, a.StudentId, a.TotalHours, a.UsedHours, a.RemainingHours })
            .ToListAsync();

        var accMap = accountRows
            .GroupBy(a => (a.CourseId, a.StudentId))
            .ToDictionary(
                g => g.Key,
                g => (
                    Total: Math.Round(g.Sum(x => x.TotalHours), 2),
                    Used: Math.Round(g.Sum(x => x.UsedHours), 2),
                    Rem: Math.Round(g.Sum(x => x.RemainingHours), 2)
                ));

        var byCourse = enrolledRows
            .GroupBy(x => x.CourseId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(s => s.StudentId).Select(sg =>
                {
                    var s = sg.First();
                    accMap.TryGetValue((s.CourseId, s.StudentId), out var acc);
                    return new CourseStudentDto
                    {
                        StudentId = s.StudentId,
                        StudentNo = s.StudentNo ?? string.Empty,
                        RealName = s.RealName ?? string.Empty,
                        Gender = s.Gender,
                        Grade = s.Grade,
                        Mobile = s.Mobile,
                        TotalHours = acc.Total,
                        UsedHours = acc.Used,
                        RemainingHours = acc.Rem,
                        Status = s.Status
                    };
                }).ToList());

        foreach (var item in list)
        {
            item.Students = byCourse.TryGetValue(item.Id, out var students) ? students : [];
            item.StudentCount = item.Students.Count;
        }
    }

    /// <summary>编辑课程时批量调整在读学员剩余课时（同步维护总购课课时恒等，未开户且目标课时 > 0 时自动开户）</summary>
    private async Task SyncCourseStudentHoursAsync(long courseId, List<CourseStudentHoursPatch> patches)
    {
        var enrolledStudentIds = (await _courseStudentRepo.AsQueryable()
            .Where(x => x.CourseId == courseId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.StudentId)
            .ToListAsync()).ToHashSet();

        foreach (var patch in patches.GroupBy(x => x.StudentId).Select(g => g.Last()))
        {
            if (patch.StudentId <= 0 || !enrolledStudentIds.Contains(patch.StudentId)) continue;
            if (patch.RemainingHours < 0)
            {
                throw BusinessException.Param("学员剩余课时不能小于 0");
            }

            var targetRem = Math.Round(patch.RemainingHours, 2);
            var existing = await _studentCourseAccountRepo.AsQueryable()
                .Where(a => a.CourseId == courseId && a.StudentId == patch.StudentId && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
                .OrderBy(a => a.Id)
                .FirstAsync();

            if (existing is not null)
            {
                if (existing.RemainingHours == targetRem) continue;
                var delta = targetRem - existing.RemainingHours;
                existing.RemainingHours = targetRem;
                var adjustedTotal = existing.TotalHours + delta;
                existing.TotalHours = Math.Max(existing.UsedHours + targetRem, Math.Max(0m, adjustedTotal));
                existing.Status = (int)CommonStatus.Enabled;
                CurrentUser.FillUpdate(existing, CurrentUser.UserId);
                await _studentCourseAccountRepo.Updateable(existing)
                    .UpdateColumns(a => new { a.TotalHours, a.RemainingHours, a.Status, a.UpdatedTime, a.UpdatedUserId })
                    .ExecuteCommandAsync();
            }
            else if (targetRem > 0)
            {
                var account = new StudentCourseAccount
                {
                    StudentId = patch.StudentId,
                    CourseId = courseId,
                    TotalHours = targetRem,
                    UsedHours = 0,
                    FrozenHours = 0,
                    RemainingHours = targetRem,
                    Status = (int)CommonStatus.Enabled
                };
                CurrentUser.FillCreate(account, CurrentUser.TenantId, CurrentUser.UserId);
                await _studentCourseAccountRepo.Insertable(account).ExecuteCommandAsync();
            }
        }
    }

    private async Task<string> GenerateCourseNoAsync()
    {
        var max = await _courseRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId)
            .MaxAsync(x => x.CourseNo);

        var sequence = 1;
        if (!string.IsNullOrEmpty(max) && max.StartsWith("C") && int.TryParse(max[1..], out var parsed))
        {
            sequence = parsed + 1;
        }

        return $"C{sequence:000000}";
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
