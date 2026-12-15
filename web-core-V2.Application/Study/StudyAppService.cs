using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Points;
using web_core_V2.Application.Study.Dto;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Application.Study;

/// <summary>学习档案与错题本服务（doc 23）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class StudyAppService : IStudyAppService, IDynamicApiController, IScoped
{
    private readonly IMessageWriter? _messageWriter;
    private readonly IDataScopeService _dataScope;

    private readonly ISqlSugarClient _sqlSugarClient;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo;
    private readonly IRepository<StudyRecordTag> _studyRecordTagRepo;
    private readonly IRepository<StudyTag> _studyTagRepo;
    private readonly IRepository<Teacher> _teacherRepo;
    private readonly IRepository<WrongQuestion> _wrongQuestionRepo;
    private readonly IRepository<StudentPointRecord> _pointRepo;

    public StudyAppService(
        IDataScopeService dataScope,
        ISqlSugarClient sqlSugarClient,
        IRepository<Schedule> scheduleRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Student> studentRepo,
        IRepository<StudyRecord> studyRecordRepo,
        IRepository<StudyRecordTag> studyRecordTagRepo,
        IRepository<StudyTag> studyTagRepo,
        IRepository<Teacher> teacherRepo,
        IRepository<WrongQuestion> wrongQuestionRepo,
        IRepository<StudentPointRecord> pointRepo,
        IMessageWriter? messageWriter = null)
    {
        _dataScope = dataScope;
        _sqlSugarClient = sqlSugarClient;
        _scheduleRepo = scheduleRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _studentRepo = studentRepo;
        _studyRecordRepo = studyRecordRepo;
        _studyRecordTagRepo = studyRecordTagRepo;
        _studyTagRepo = studyTagRepo;
        _teacherRepo = teacherRepo;
        _wrongQuestionRepo = wrongQuestionRepo;
        _pointRepo = pointRepo;

        _messageWriter = messageWriter;
    }

    [Route("/api/study-records")]
    [HttpGet]
    public async Task<PagedResult<StudyRecordDto>> GetPagedAsync([FromQuery] StudyQueryInput query)
    {
        RefAsync<int> total = 0;

        var stmt = _studyRecordRepo.AsQueryable()
            .InnerJoin<Student>((sr, s) => sr.StudentId == s.Id)
            .InnerJoin<Teacher>((sr, s, t) => sr.TeacherId == t.Id)
            .LeftJoin<Schedule>((sr, s, t, sch) => sr.ScheduleId == sch.Id)
            .LeftJoin<Course>((sr, s, t, sch, c) => sch.CourseId == c.Id)
            .Where((sr, s, t, sch, c) => sr.TenantId == CurrentUser.TenantId && sr.IsDeleted == false)
            .WhereIF(query.StudentId.HasValue, (sr, s, t, sch, c) => sr.StudentId == query.StudentId!.Value)
            .WhereIF(query.ScheduleId.HasValue, (sr, s, t, sch, c) => sr.ScheduleId == query.ScheduleId!.Value)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                (sr, s, t, sch, c) => s.RealName.Contains(query.Keyword!) || sr.Summary!.Contains(query.Keyword!));

        if (query.CourseId.HasValue)
        {
            stmt = stmt.Where((sr, s, t, sch, c) => sch.CourseId == query.CourseId!.Value);
        }

        var isAdmin = CurrentUser.IsAdmin;
        if (!isAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
            {
                var teacherId = CurrentUser.RequireTeacherId();
                stmt = stmt.Where((sr, s, t, sch, c) => sr.TeacherId == teacherId ||
                    SqlFunc.Subqueryable<CourseTeacher>()
                        .Where(ct => ct.CourseId == sch.CourseId && ct.TeacherId == teacherId && ct.IsDeleted == false)
                        .Any());
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                stmt = childIds.Count == 0
                    ? stmt.Where((sr, s, t, sch, c) => false)
                    : stmt.Where((sr, s, t, sch, c) => childIds.Contains(sr.StudentId));
            }
            else
            {
                var studentId = await _dataScope.RequireStudentIdAsync();
                stmt = stmt.Where((sr, s, t, sch, c) => sr.StudentId == studentId);
            }
        }

        var items = await stmt
            .OrderByDescending((sr, s, t, sch, c) => sr.CreatedTime)
            .Select((sr, s, t, sch, c) => new StudyRecordDto
            {
                Id = sr.Id,
                StudentId = sr.StudentId,
                StudentName = s.RealName,
                TeacherId = sr.TeacherId,
                TeacherName = t.RealName,
                ScheduleId = sr.ScheduleId,
                CourseId = sch.CourseId,
                CourseName = c.CourseName,
                ScheduleStartTime = sch.StartTime,
                ScheduleEndTime = sch.EndTime,
                Summary = sr.Summary,
                Performance = sr.Performance,
                Weakness = sr.Weakness,
                NextPlan = sr.NextPlan,
                Rating = sr.Rating,
                HasFlower = sr.HasFlower,
                CreatedTime = sr.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        if (items.Count > 0)
        {
            var ids = items.Select(x => x.Id).ToList();
            var tags = await _studyRecordTagRepo.AsQueryable()
                .InnerJoin<StudyTag>((srt, tag) => srt.TagId == tag.Id)
                .Where((srt, tag) => ids.Contains(srt.StudyRecordId))
                .Select((srt, tag) => new
                {
                    srt.StudyRecordId,
                    TagId = tag.Id,
                    tag.Name,
                    tag.Type
                })
                .ToListAsync();

            foreach (var item in items)
            {
                item.Tags = tags.Where(x => x.StudyRecordId == item.Id)
                    .Select(x => new StudyTagDto { Id = x.TagId, Name = x.Name, Type = x.Type })
                    .ToList();
            }
        }

        return new PagedResult<StudyRecordDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/study-records/{id:long}")]
    [HttpGet]
    public async Task<StudyRecordDto> GetAsync(long id)
    {
        var record = await _studyRecordRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("学习记录不存在");

        if (!await _dataScope.CanAccessStudentAsync(record.StudentId))
        {
            throw BusinessException.Forbidden("无权查看该学习记录");
        }

        var dto = new StudyRecordDto
        {
            Id = record.Id,
            StudentId = record.StudentId,
            TeacherId = record.TeacherId,
            ScheduleId = record.ScheduleId,
            Summary = record.Summary,
            Performance = record.Performance,
            Weakness = record.Weakness,
            NextPlan = record.NextPlan,
            Rating = record.Rating,
            HasFlower = record.HasFlower,
            CreatedTime = record.CreatedTime
        };

        dto.StudentName = await _studentRepo.AsQueryable()
            .Where(x => x.Id == record.StudentId)
            .Select(x => x.RealName)
            .FirstAsync() ?? string.Empty;

        dto.TeacherName = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == record.TeacherId)
            .Select(x => x.RealName)
            .FirstAsync() ?? string.Empty;

        dto.Tags = await _studyRecordTagRepo.AsQueryable()
            .InnerJoin<StudyTag>((srt, tag) => srt.TagId == tag.Id)
            .Where((srt, tag) => srt.StudyRecordId == id)
            .Select((srt, tag) => new StudyTagDto { Id = tag.Id, Name = tag.Name, Type = tag.Type })
            .ToListAsync();

        return dto;
    }

    private async Task<long> ResolveFeedbackTeacherIdAsync(long? scheduleId)
    {
        if (CurrentUser.GetTeacherId() is { } ownTeacherId && ownTeacherId > 0)
        {
            return ownTeacherId;
        }

        if (CurrentUser.IsAdmin)
        {
            if (scheduleId.HasValue)
            {
                var schTeacherId = await _scheduleRepo.AsQueryable()
                    .Where(x => x.Id == scheduleId.Value && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                    .Select(x => x.TeacherId)
                    .FirstAsync();
                if (schTeacherId > 0)
                {
                    return schTeacherId;
                }
            }

            var fallbackTeacherId = await _teacherRepo.AsQueryable()
                .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .OrderBy(x => x.Id)
                .Select(x => x.Id)
                .FirstAsync();
            return fallbackTeacherId;
        }

        return CurrentUser.RequireTeacherId();
    }

    private async Task SyncFeedbackPointsAsync(StudyRecord record, int? previousRating)
    {
        var newPts = PointAppService.MapRatingToPoints(record.Rating);
        var oldPts = previousRating.HasValue ? PointAppService.MapRatingToPoints(previousRating.Value) : 0m;
        var delta = Math.Round(newPts - oldPts, 1);
        if (previousRating.HasValue && delta == 0m)
        {
            return;
        }

        var remark = previousRating.HasValue
            ? $"课后反馈评分调整（{previousRating.Value}星 → {record.Rating}星）"
            : $"课后反馈 {record.Rating} 星评分";

        var pointRecord = new StudentPointRecord
        {
            StudentId = record.StudentId,
            SourceType = PointAppService.SourceFeedback,
            Points = delta,
            RelatedId = record.Id,
            ScheduleId = record.ScheduleId,
            Remark = remark,
            OperatorId = CurrentUser.UserId
        };
        CurrentUser.FillCreate(pointRecord, CurrentUser.TenantId, CurrentUser.UserId);
        await _pointRepo.Insertable(pointRecord).ExecuteCommandAsync();
    }

    [Route("/api/study-records")]
    [HttpPost]
    [OperationLog("Study", "Create")]
    public async Task<long> CreateAsync([FromBody] CreateStudyRecordInput input)
    {
        CurrentUser.RequireAdminOrTeacher();
        var teacherId = await ResolveFeedbackTeacherIdAsync(input.ScheduleId);

        // 防止同一课次给同一学生无限重复发反馈：已存在则直接更新（幂等 upsert）
        StudyRecord? existing = null;
        if (input.ScheduleId.HasValue)
        {
            existing = await _studyRecordRepo.AsQueryable()
                .Where(x => x.TenantId == CurrentUser.TenantId &&
                            x.ScheduleId == input.ScheduleId.Value &&
                            x.StudentId == input.StudentId &&
                            x.IsDeleted == false)
                .OrderByDescending(x => x.CreatedTime)
                .FirstAsync();
        }

        if (existing is not null)
        {
            var prevRating = existing.Rating;
            existing.Summary = input.Summary;
            existing.Performance = input.Performance;
            existing.Weakness = input.Weakness;
            existing.NextPlan = input.NextPlan;
            existing.Rating = input.Rating;
            existing.HasFlower = input.HasFlower;
            CurrentUser.FillUpdate(existing, CurrentUser.UserId);

            _sqlSugarClient.AsTenant().BeginTran();
            try
            {
                await _studyRecordRepo.Updateable(existing).ExecuteCommandAsync();
                await SyncTagsAsync(existing.Id, input.TagIds);
                await SyncFeedbackPointsAsync(existing, prevRating);
                _sqlSugarClient.AsTenant().CommitTran();
            }
            catch
            {
                _sqlSugarClient.AsTenant().RollbackTran();
                throw;
            }

            await NotifyStudentAndParentsAsync(existing);
            return existing.Id;
        }

        var record = new StudyRecord
        {
            StudentId = input.StudentId,
            TeacherId = teacherId,
            ScheduleId = input.ScheduleId,
            Summary = input.Summary,
            Performance = input.Performance,
            Weakness = input.Weakness,
            NextPlan = input.NextPlan,
            Rating = input.Rating,
            HasFlower = input.HasFlower
        };
        CurrentUser.FillCreate(record, CurrentUser.TenantId, CurrentUser.UserId);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            record.Id = await _studyRecordRepo.Insertable(record).ExecuteReturnBigIdentityAsync();
            await SyncTagsAsync(record.Id, input.TagIds);
            await SyncFeedbackPointsAsync(record, null);
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        await NotifyStudentAndParentsAsync(record);

        return record.Id;
    }

    /// <summary>课后反馈写入后同时推送给学生本人（如有账号）和该学生的所有家长（评语 + 评分 + 积分变动）</summary>
    private async Task NotifyStudentAndParentsAsync(StudyRecord record)
    {
        if (_messageWriter is null)
        {
            return;
        }

        var studentName = await _studentRepo.AsQueryable()
            .Where(x => x.Id == record.StudentId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.RealName)
            .FirstAsync() ?? "同学";

        var summary = string.IsNullOrWhiteSpace(record.Summary)
            ? "老师已完成本节课的学习反馈"
            : record.Summary!;

        var pts = PointAppService.MapRatingToPoints(record.Rating);
        var ptsText = pts > 0 ? $"，积分 +{pts:0.#}" : pts < 0 ? $"，积分 {pts:0.#}" : "";
        var flowerText = record.HasFlower ? "，并送出一朵小红花" : "";
        var body = $"老师评分：{record.Rating} 星{flowerText}{ptsText}。{summary}";

        await _messageWriter.SendToStudentAsync(
            CurrentUser.TenantId,
            record.StudentId,
            MessageType.Study,
            "收到新的课堂反馈",
            body,
            RelatedType.Schedule,
            record.ScheduleId);

        await _messageWriter.SendToParentsOfStudentsAsync(
            CurrentUser.TenantId,
            [record.StudentId],
            MessageType.Study,
            $"{studentName} 的课堂反馈",
            body,
            RelatedType.Schedule,
            record.ScheduleId);
    }

    [Route("/api/study-records/{id:long}")]
    [HttpPut]
    [OperationLog("Study", "Update")]
    public async Task<long> UpdateStudyRecordAsync(long id, [FromBody] UpdateStudyRecordInput input)
    {
        CurrentUser.RequireAdminOrTeacher();

        var record = await _studyRecordRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("学习记录不存在");

        if (!await _dataScope.CanAccessStudentAsync(record.StudentId))
        {
            throw BusinessException.Forbidden("无权查看该学习记录");
        }

        var prevRating = record.Rating;
        record.StudentId = input.StudentId;
        record.ScheduleId = input.ScheduleId;
        record.Summary = input.Summary;
        record.Performance = input.Performance;
        record.Weakness = input.Weakness;
        record.NextPlan = input.NextPlan;
        record.Rating = input.Rating;
        record.HasFlower = input.HasFlower;
        CurrentUser.FillUpdate(record, CurrentUser.UserId);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            await _studyRecordRepo.Updateable(record).ExecuteCommandAsync();
            await SyncTagsAsync(id, input.TagIds);
            await SyncFeedbackPointsAsync(record, prevRating);
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        await NotifyStudentAndParentsAsync(record);
        return id;
    }

    /// <summary>
    /// 保存课堂记录：为本节课出勤学生批量生成学习档案（doc 30.4）
    /// </summary>
    [Route("/api/study-records/class-record/{scheduleId:long}")]
    [HttpPost]
    [OperationLog("Study", "ClassRecord")]
    public async Task<int> CreateClassRecordAsync(long scheduleId, [FromBody] ClassRecordInput input)
    {
        CurrentUser.RequireAdminOrTeacher();

        var schedule = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == scheduleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("课程不存在");

        var teacherId = CurrentUser.IsAdmin
            ? (CurrentUser.GetTeacherId() ?? schedule.TeacherId)
            : CurrentUser.RequireTeacherId();

        if (!CurrentUser.IsAdmin && schedule.TeacherId != teacherId)
        {
            throw BusinessException.Forbidden("无权操作该课程");
        }

        var studentIds = input.StudentIds.Count > 0
            ? input.StudentIds
            : await _scheduleStudentRepo.AsQueryable()
                .Where(x => x.ScheduleId == scheduleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.StudentId)
                .ToListAsync();

        if (studentIds.Count == 0)
        {
            return 0;
        }

        var validStudents = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && studentIds.Contains(x.Id))
            .Select(x => x.Id)
            .ToListAsync();
        if (validStudents.Count != studentIds.Count)
        {
            throw BusinessException.Param("包含不存在或非本机构的学生");
        }
        if (!CurrentUser.IsAdmin)
        {
            foreach (var sid in validStudents)
            {
                if (!await _dataScope.CanAccessStudentAsync(sid))
                {
                    throw BusinessException.Forbidden("包含无权操作的学生");
                }
            }
        }

        var now = DateTime.UtcNow;
        var records = validStudents.Select(studentId =>
        {
            var record = new StudyRecord
            {
                StudentId = studentId,
                TeacherId = teacherId,
                ScheduleId = scheduleId,
                Summary = input.Summary,
                Performance = input.Performance,
                Weakness = input.Weakness,
                NextPlan = input.NextPlan,
                Rating = input.Rating,
                HasFlower = input.HasFlower
            };
            CurrentUser.FillCreate(record, CurrentUser.TenantId, CurrentUser.UserId);
            return record;
        }).ToArray();

        foreach (var rec in records)
        {
            rec.Id = await _studyRecordRepo.Insertable(rec).ExecuteReturnBigIdentityAsync();
            var pts = PointAppService.MapRatingToPoints(rec.Rating);
            if (pts > 0)
            {
                await _pointRepo.Insertable(new StudentPointRecord
                {
                    TenantId = CurrentUser.TenantId,
                    StudentId = rec.StudentId,
                    SourceType = PointAppService.SourceFeedback,
                    Points = pts,
                    RelatedId = rec.Id,
                    ScheduleId = rec.ScheduleId,
                    Remark = $"课后反馈 {rec.Rating} 星评分",
                    OperatorId = CurrentUser.UserId,
                    CreatedTime = now,
                    CreatedUserId = CurrentUser.UserId
                }).ExecuteCommandAsync();
            }
        }
        return records.Length;
    }

    [Route("/api/study-records/tags")]
    [HttpGet]
    public async Task<List<StudyTagDto>> GetTagsAsync()
    {
        return await _studyTagRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
            .Select(x => new StudyTagDto { Id = x.Id, Name = x.Name, Type = x.Type })
            .ToListAsync();
    }

    [Route("/api/study-records/tags")]
    [HttpPost]
    public async Task<long> CreateTagAsync([FromBody] CreateStudyTagInput input)
    {
        var exists = await _studyTagRepo.AsQueryable()
            .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.Name == input.Name && x.IsDeleted == false);

        if (exists)
        {
            throw new BusinessException(ErrorCode.AlreadyExists, "标签已存在");
        }

        var tag = new StudyTag
        {
            Name = input.Name,
            Type = input.Type,
            Status = (int)CommonStatus.Enabled
        };
        CurrentUser.FillCreate(tag, CurrentUser.TenantId, CurrentUser.UserId);

        return await _studyTagRepo.Insertable(tag).ExecuteReturnBigIdentityAsync();
    }

    #region 错题本

    [Route("/api/wrong-questions")]
    [HttpGet]
    public async Task<PagedResult<WrongQuestionDto>> GetWrongQuestionsAsync([FromQuery] PagedRequest query)
    {
        RefAsync<int> total = 0;

        var stmt = _wrongQuestionRepo.AsQueryable()
            .InnerJoin<Student>((w, s) => w.StudentId == s.Id)
            .InnerJoin<Course>((w, s, c) => w.CourseId == c.Id)
            .Where((w, s, c) => w.TenantId == CurrentUser.TenantId && w.IsDeleted == false)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword), (w, s, c) => w.Title.Contains(query.Keyword!));

        if (!CurrentUser.IsAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
            {
                var teacherId = CurrentUser.RequireTeacherId();
                stmt = stmt.Where((w, s, c) => c.TeacherId == teacherId ||
                    SqlFunc.Subqueryable<CourseTeacher>()
                        .Where(ct => ct.CourseId == c.Id && ct.TeacherId == teacherId && ct.IsDeleted == false)
                        .Any());
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                stmt = childIds.Count == 0
                    ? stmt.Where((w, s, c) => false)
                    : stmt.Where((w, s, c) => childIds.Contains(w.StudentId));
            }
            else
            {
                var studentId = await _dataScope.RequireStudentIdAsync();
                stmt = stmt.Where((w, s, c) => w.StudentId == studentId);
            }
        }

        var items = await stmt
            .OrderByDescending((w, s, c) => w.CreatedTime)
            .Select((w, s, c) => new WrongQuestionDto
            {
                Id = w.Id,
                StudentId = w.StudentId,
                StudentName = s.RealName,
                CourseId = w.CourseId,
                CourseName = c.CourseName,
                Title = w.Title,
                Content = w.Content,
                CorrectAnswer = w.CorrectAnswer,
                ErrorReason = w.ErrorReason,
                Analysis = w.Analysis,
                Status = w.Status,
                CreatedTime = w.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<WrongQuestionDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/wrong-questions")]
    [HttpPost]
    [OperationLog("Study", "CreateWrongQuestion")]
    public async Task<long> CreateWrongQuestionAsync([FromBody] WrongQuestionInput input)
    {
        if (!await _dataScope.CanAccessStudentAsync(input.StudentId))
        {
            throw BusinessException.Forbidden("无权为该学生创建错题");
        }

        var entity = new WrongQuestion
        {
            StudentId = input.StudentId,
            CourseId = input.CourseId,
            SubmissionId = input.SubmissionId,
            Title = input.Title,
            Content = input.Content,
            CorrectAnswer = input.CorrectAnswer,
            ErrorReason = input.ErrorReason,
            Analysis = input.Analysis,
            Status = (int)StudyStatus.Normal
        };
        CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

        return await _wrongQuestionRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();
    }

    [Route("/api/wrong-questions/{id:long}")]
    [HttpPut]
    [OperationLog("Study", "UpdateWrongQuestion")]
    public async Task<long> UpdateWrongQuestionApiAsync(long id, [FromBody] WrongQuestionInput input)
    {
        var entity = await _wrongQuestionRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("错题不存在");

        if (!await _dataScope.CanAccessStudentAsync(entity.StudentId))
        {
            throw BusinessException.Forbidden("无权修改该错题");
        }

        entity.Title = input.Title;
        entity.Content = input.Content;
        entity.CorrectAnswer = input.CorrectAnswer;
        entity.ErrorReason = input.ErrorReason;
        entity.Analysis = input.Analysis;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _wrongQuestionRepo.Updateable(entity).ExecuteCommandAsync();
            return id;
    }

    [Route("/api/wrong-questions/{id:long}")]
    [HttpDelete]
    [OperationLog("Study", "DeleteWrongQuestion")]
    public async Task<bool> DeleteWrongQuestionApiAsync(long id)
    {
        var entity = await _wrongQuestionRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("错题不存在");

        if (!await _dataScope.CanAccessStudentAsync(entity.StudentId))
        {
            throw BusinessException.Forbidden("无权删除该错题");
        }

        entity.IsDeleted = true;
        entity.Status = (int)StudyStatus.Archived;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _wrongQuestionRepo.Updateable(entity)
            .UpdateColumns(x => new { x.IsDeleted, x.Status, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();
            return true;
    }

    #endregion

    private async Task SyncTagsAsync(long recordId, List<long> tagIds)
    {
        await _studyRecordTagRepo.Deleteable()
            .Where(x => x.StudyRecordId == recordId && x.TenantId == CurrentUser.TenantId)
            .ExecuteCommandAsync();

        if (tagIds.Count == 0)
        {
            return;
        }

        var rows = tagIds.Distinct().Select(tagId =>
        {
            var row = new StudyRecordTag { StudyRecordId = recordId, TagId = tagId };
            CurrentUser.FillCreate(row, CurrentUser.TenantId, CurrentUser.UserId);
            return row;
        }).ToArray();

        await _studyRecordTagRepo.Insertable(rows).ExecuteCommandAsync();
    }
}
