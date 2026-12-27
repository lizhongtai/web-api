using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Homeworks.Dto;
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

namespace web_core_V2.Application.Homeworks;

/// <summary>作业服务（doc 23 / doc 26）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class HomeworkAppService : IHomeworkAppService, IDynamicApiController, IScoped
{
    private const string OfflineSubmitMarker = "【线下提交】";

    private static bool IsOfflineContent(string? content) =>
        string.Equals(content?.Trim(), OfflineSubmitMarker, StringComparison.Ordinal);

    private readonly IMessageWriter _messageWriter;
    private readonly ParentUserLookup _parentLookup;
    private readonly IStorageService _storage;

    private readonly ISqlSugarClient _sqlSugarClient;
    private readonly IRepository<Course> _courseRepo;
    private readonly IRepository<CourseStudent> _courseStudentRepo;
    private readonly IRepository<FileResource> _fileResourceRepo;
    private readonly IRepository<Homework> _homeworkRepo;
    private readonly IRepository<HomeworkFeedback> _homeworkFeedbackRepo;
    private readonly IRepository<HomeworkFile> _homeworkFileRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo;
    private readonly IRepository<ParentConfirmation> _parentConfirmationRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<Submission> _submissionRepo;
    private readonly IRepository<SubmissionFile> _submissionFileRepo;
    private readonly IRepository<Teacher> _teacherRepo;

    private readonly IDataScopeService _dataScope;

    public HomeworkAppService(
        IDataScopeService dataScope,
        ISqlSugarClient sqlSugarClient,
        IMessageWriter messageWriter,
        ParentUserLookup parentLookup,
        IStorageService storage,
        IRepository<Course> courseRepo,
        IRepository<CourseStudent> courseStudentRepo,
        IRepository<FileResource> fileResourceRepo,
        IRepository<Homework> homeworkRepo,
        IRepository<HomeworkFeedback> homeworkFeedbackRepo,
        IRepository<HomeworkFile> homeworkFileRepo,
        IRepository<HomeworkStudent> homeworkStudentRepo,
        IRepository<ParentConfirmation> parentConfirmationRepo,
        IRepository<ParentStudent> parentStudentRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Student> studentRepo,
        IRepository<Submission> submissionRepo,
        IRepository<SubmissionFile> submissionFileRepo,
        IRepository<Teacher> teacherRepo)
    {
        _dataScope = dataScope;
        _sqlSugarClient = sqlSugarClient;
        _courseRepo = courseRepo;
        _courseStudentRepo = courseStudentRepo;
        _fileResourceRepo = fileResourceRepo;
        _homeworkRepo = homeworkRepo;
        _homeworkFeedbackRepo = homeworkFeedbackRepo;
        _homeworkFileRepo = homeworkFileRepo;
        _homeworkStudentRepo = homeworkStudentRepo;
        _parentConfirmationRepo = parentConfirmationRepo;
        _parentStudentRepo = parentStudentRepo;
        _scheduleRepo = scheduleRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _studentRepo = studentRepo;
        _submissionRepo = submissionRepo;
        _submissionFileRepo = submissionFileRepo;
        _teacherRepo = teacherRepo;

        _messageWriter = messageWriter;
        _parentLookup = parentLookup;
        _storage = storage;
    }

    /// <summary>清洗富文本 HTML 标签、反转义实体并折叠空白后截断为纯文本摘要</summary>
    private static string? CleanPreviewText(string? raw, int maxLen = 60)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = Regex.Replace(raw, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.Length > maxLen ? text[..maxLen] + "…" : text;
    }

    /// <summary>批量回填作业关联课次的上课时间与上课老师姓名</summary>
    private async Task FillScheduleInfoAsync(List<HomeworkListDto> items)
    {
        var scheduleIds = items
            .Where(x => x.ScheduleId.HasValue && x.ScheduleId.Value > 0)
            .Select(x => x.ScheduleId!.Value)
            .Distinct()
            .ToList();

        if (scheduleIds.Count == 0)
        {
            return;
        }

        var rows = await _scheduleRepo.AsQueryable()
            .LeftJoin<Teacher>((s, t) => s.TeacherId == t.Id)
            .Where((s, t) => scheduleIds.Contains(s.Id) &&
                             s.TenantId == CurrentUser.TenantId &&
                             s.IsDeleted == false)
            .Select((s, t) => new
            {
                s.Id,
                s.StartTime,
                s.EndTime,
                TeacherName = t.RealName
            })
            .ToListAsync();

        var map = rows.ToDictionary(x => x.Id);
        foreach (var item in items)
        {
            if (item.ScheduleId.HasValue && map.TryGetValue(item.ScheduleId.Value, out var sch))
            {
                item.ScheduleStartTime = sch.StartTime;
                item.ScheduleEndTime = sch.EndTime;
                item.ScheduleTeacherName = sch.TeacherName;
                if (string.IsNullOrWhiteSpace(item.TeacherName) && !string.IsNullOrWhiteSpace(sch.TeacherName))
                {
                    item.TeacherName = sch.TeacherName;
                }
            }
        }
    }

    [Route("/api/homeworks")]
    [HttpGet]
    public async Task<PagedResult<HomeworkListDto>> GetPagedAsync([FromQuery] HomeworkQueryInput query)
    {
        RefAsync<int> total = 0;

        var isAdmin = CurrentUser.IsAdmin;
        var isTeacherOrAdmin = isAdmin || CurrentUser.IsInRole(AppConstants.Role.Teacher);
        long? myStudentId = null;
        var stmt = _homeworkRepo.AsQueryable()
            .InnerJoin<Course>((h, c) => h.CourseId == c.Id)
            .Where((h, c) => h.TenantId == CurrentUser.TenantId && h.IsDeleted == false)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword), (h, c) => h.Title.Contains(query.Keyword!))
            .WhereIF(query.CourseId.HasValue, (h, c) => h.CourseId == query.CourseId!.Value)
            .WhereIF(query.Status.HasValue, (h, c) => h.Status == query.Status!.Value);

        if (!isAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
            {
                var teacherId = CurrentUser.RequireTeacherId();
                stmt = stmt.Where((h, c) => h.TeacherId == teacherId ||
                    SqlFunc.Subqueryable<CourseTeacher>()
                        .Where(ct => ct.CourseId == h.CourseId && ct.TeacherId == teacherId && ct.IsDeleted == false)
                        .Any());
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                if (childIds.Count == 0)
                {
                    stmt = stmt.Where((h, c) => false);
                }
                else
                {
                    stmt = stmt.Where((h, c) => SqlFunc.Subqueryable<HomeworkStudent>()
                        .Where(hs => hs.HomeworkId == h.Id && childIds.Contains(hs.StudentId) && hs.IsDeleted == false)
                        .Any());
                }
            }
            else
            {
                // 学生账号即使 JWT 缺 student_id Claim 也必须通过 DataScopeService 反查，禁止跳过过滤
                var selfId = await _dataScope.RequireStudentIdAsync();
                myStudentId = selfId;
                stmt = stmt.Where((h, c) => SqlFunc.Subqueryable<HomeworkStudent>()
                    .Where(hs => hs.HomeworkId == h.Id && hs.StudentId == selfId && hs.IsDeleted == false)
                    .Any());
            }
        }

        var rawItems = await stmt
            .OrderByDescending((h, c) => h.CreatedTime)
            .Select((h, c) => new
            {
                h.Id,
                h.Title,
                h.Content,
                h.CourseId,
                c.CourseName,
                h.ScheduleId,
                h.TeacherId,
                h.Deadline,
                h.ScoreEnabled,
                h.MaxScore,
                h.Status,
                StudentCount = SqlFunc.Subqueryable<HomeworkStudent>()
                    .Where(hs => hs.HomeworkId == h.Id && hs.IsDeleted == false)
                    .Count(),
                SubmittedCount = SqlFunc.Subqueryable<HomeworkStudent>()
                    .Where(hs => hs.HomeworkId == h.Id && hs.IsDeleted == false &&
                                 hs.Status >= (int)HomeworkStudentStatus.Submitted)
                    .Count(),
                ReviewedCount = SqlFunc.Subqueryable<HomeworkStudent>()
                    .Where(hs => hs.HomeworkId == h.Id && hs.IsDeleted == false &&
                                 hs.Status >= (int)HomeworkStudentStatus.Reviewed)
                    .Count(),
                h.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        var items = rawItems.Select(x => new HomeworkListDto
        {
            Id = x.Id,
            Title = x.Title,
            ContentPreview = CleanPreviewText(x.Content),
            CourseId = x.CourseId,
            CourseName = x.CourseName,
            ScheduleId = x.ScheduleId,
            Deadline = x.Deadline,
            ScoreEnabled = x.ScoreEnabled,
            MaxScore = x.MaxScore,
            Status = x.Status,
            StudentCount = x.StudentCount,
            SubmittedCount = x.SubmittedCount,
            ReviewedCount = x.ReviewedCount,
            CreatedTime = x.CreatedTime
        }).ToList();

        if (items.Count > 0)
        {
            var homeworkIds = items.Select(x => x.Id).Distinct().ToList();

            // 批量 1：统计每份作业的示范资料附件数
            var fileCounts = await _homeworkFileRepo.AsQueryable()
                .Where(hf => homeworkIds.Contains(hf.HomeworkId) &&
                             hf.TenantId == CurrentUser.TenantId &&
                             hf.IsDeleted == false)
                .GroupBy(hf => hf.HomeworkId)
                .Select(hf => new { HomeworkId = hf.HomeworkId, Cnt = SqlFunc.AggregateCount(hf.Id) })
                .ToListAsync();
            var fileCountMap = fileCounts.ToDictionary(x => x.HomeworkId, x => x.Cnt);

            // 批量 2：查布置老师姓名
            var teacherIds = rawItems.Select(x => x.TeacherId).Where(x => x > 0).Distinct().ToList();
            var teacherNameMap = new Dictionary<long, string>();
            if (teacherIds.Count > 0)
            {
                var teachers = await _teacherRepo.AsQueryable()
                    .Where(t => teacherIds.Contains(t.Id) && t.TenantId == CurrentUser.TenantId)
                    .Select(t => new { t.Id, t.RealName })
                    .ToListAsync();
                teacherNameMap = teachers.ToDictionary(x => x.Id, x => x.RealName);
            }

            var teacherIdByHw = rawItems.ToDictionary(x => x.Id, x => x.TeacherId);
            foreach (var item in items)
            {
                if (fileCountMap.TryGetValue(item.Id, out var fc))
                {
                    item.FileCount = fc;
                }
                if (teacherIdByHw.TryGetValue(item.Id, out var tid) && teacherNameMap.TryGetValue(tid, out var tname))
                {
                    item.TeacherName = tname;
                }
            }

            await FillScheduleInfoAsync(items);

            // 批量 3（老师/管理员）：迟交人数 + 前 3 位未交学员姓名
            if (isTeacherOrAdmin)
            {
                var rosterRows = await _homeworkStudentRepo.AsQueryable()
                    .InnerJoin<Student>((hs, s) => hs.StudentId == s.Id)
                    .LeftJoin<Submission>((hs, s, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
                    .LeftJoin<SysUser>((hs, s, sub, u) => s.UserId == u.Id && u.IsDeleted == false)
                    .Where((hs, s, sub, u) => homeworkIds.Contains(hs.HomeworkId) &&
                                               hs.TenantId == CurrentUser.TenantId &&
                                               hs.IsDeleted == false)
                    .Select((hs, s, sub, u) => new
                    {
                        hs.HomeworkId,
                        hs.StudentId,
                        s.RealName,
                        AvatarUrl = u.AvatarUrl,
                        hs.Status,
                        SubId = SqlFunc.IsNull(sub.Id, 0L),
                        SubStatus = SqlFunc.IsNull(sub.Status, 0),
                        IsLate = SqlFunc.IsNull(sub.IsLate, false),
                        SubmitTime = (DateTime?)sub.SubmitTime
                    })
                    .ToListAsync();

                var rosterByHw = rosterRows.GroupBy(x => x.HomeworkId)
                    .ToDictionary(g => g.Key, g => g.ToList());

                foreach (var item in items)
                {
                    if (!rosterByHw.TryGetValue(item.Id, out var rows))
                    {
                        continue;
                    }

                    // 去重并按权威状态（结合 HomeworkStudent.Status 与实际存在的 Submission 记录）重算汇总，
                    // 防止任何情况下 SubmittedCount / ReviewedCount 口径漂移导致「1 人已交却没进待批改」
                    var dedup = rows.GroupBy(r => r.StudentId)
                        .Select(g =>
                        {
                            var maxHs = g.Max(r => r.Status);
                            var hasSub = g.Any(r => r.SubId > 0);
                            var maxSub = g.Where(r => r.SubId > 0).Select(r => r.SubStatus).DefaultIfEmpty(0).Max();
                            var subEff = hasSub ? Math.Max(maxSub, (int)HomeworkStudentStatus.Submitted) : (int)HomeworkStudentStatus.Pending;
                            return new
                            {
                                StudentId = g.Key,
                                RealName = g.First().RealName,
                                AvatarUrl = g.Select(r => r.AvatarUrl).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)),
                                EffStatus = Math.Max(maxHs, subEff),
                                IsLate = g.Any(r => r.IsLate),
                                SubmitTime = g.Where(r => r.SubId > 0 && r.SubmitTime.HasValue)
                                    .Select(r => r.SubmitTime)
                                    .OrderByDescending(t => t)
                                    .FirstOrDefault()
                            };
                        })
                        .ToList();

                    item.StudentCount = dedup.Count;
                    item.SubmittedCount = dedup.Count(r => r.EffStatus >= (int)HomeworkStudentStatus.Submitted);
                    item.ReviewedCount = dedup.Count(r => r.EffStatus >= (int)HomeworkStudentStatus.Reviewed);
                    item.LateCount = dedup.Count(r => r.EffStatus >= (int)HomeworkStudentStatus.Submitted && r.IsLate);
                    item.UnSubmittedNames = dedup
                        .Where(r => r.EffStatus < (int)HomeworkStudentStatus.Submitted && !string.IsNullOrWhiteSpace(r.RealName))
                        .Select(r => r.RealName)
                        .Distinct()
                        .Take(3)
                        .ToList();
                    item.StudentPreviews = dedup
                        .OrderBy(r => r.EffStatus >= (int)HomeworkStudentStatus.Submitted ? 0 : 1)
                        .ThenByDescending(r => r.EffStatus >= (int)HomeworkStudentStatus.Submitted ? (r.SubmitTime ?? DateTime.MinValue) : DateTime.MinValue)
                        .ThenBy(r => r.RealName)
                        .ThenBy(r => r.StudentId)
                        .Select(r => new HomeworkStudentPreviewDto
                        {
                            StudentId = r.StudentId,
                            RealName = r.RealName ?? string.Empty,
                            AvatarUrl = r.AvatarUrl,
                            Status = r.EffStatus >= (int)HomeworkStudentStatus.Reviewed
                                ? (int)HomeworkStudentStatus.Reviewed
                                : (r.EffStatus >= (int)HomeworkStudentStatus.Submitted
                                    ? (int)HomeworkStudentStatus.Submitted
                                    : (int)HomeworkStudentStatus.Pending),
                            IsLate = r.IsLate,
                            SubmitTime = r.EffStatus >= (int)HomeworkStudentStatus.Submitted ? r.SubmitTime : null
                        })
                        .ToList();
                }
            }
        }

        if (myStudentId.HasValue && items.Count > 0)
        {
            var homeworkIds = items.Select(x => x.Id).ToList();
            var rows = await _homeworkStudentRepo.AsQueryable()
                .Where(x => homeworkIds.Contains(x.HomeworkId) &&
                            x.StudentId == myStudentId.Value &&
                            x.TenantId == CurrentUser.TenantId &&
                            x.IsDeleted == false)
                .Select(x => new { x.HomeworkId, x.Status })
                .ToListAsync();

            foreach (var item in items)
            {
                item.MyStatus = rows.FirstOrDefault(x => x.HomeworkId == item.Id)?.Status;
            }
        }

        return new PagedResult<HomeworkListDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>
    /// 作业详情。学生/家长视角会回填 MyStatus / MyConfirmStatus（家长必须传 studentId），
    /// 教师端不回填（前端只渲染完成列表）。
    /// </summary>
    [Route("/api/homeworks/{id:long}")]
    [HttpGet]
    public async Task<HomeworkDetailDto> GetAsync(long id, [FromQuery] long? studentId = null)
    {
        var studentIdParam = studentId;
        var homework = await GetOwnedAsync(id);

        var detail = new HomeworkDetailDto
        {
            Id = homework.Id,
            Title = homework.Title,
            Content = homework.Content,
            CourseId = homework.CourseId,
            ScheduleId = homework.ScheduleId,
            Deadline = homework.Deadline,
            ScoreEnabled = homework.ScoreEnabled,
            MaxScore = homework.MaxScore,
            Status = homework.Status,
            CreatedTime = homework.CreatedTime
        };

        detail.CourseName = await _courseRepo.AsQueryable()
            .Where(x => x.Id == homework.CourseId)
            .Select(x => x.CourseName)
            .FirstAsync() ?? string.Empty;

        detail.TeacherName = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == homework.TeacherId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.RealName)
            .FirstAsync();
        detail.ContentPreview = CleanPreviewText(homework.Content);
        await FillScheduleInfoAsync([detail]);

        var hwFiles = await _homeworkFileRepo.AsQueryable()
            .InnerJoin<FileResource>((hf, fr) => hf.FileId == fr.Id)
            .Where((hf, fr) => hf.HomeworkId == id && hf.IsDeleted == false && fr.IsDeleted == false)
            .OrderBy((hf, fr) => hf.SortNo)
            .Select((hf, fr) => new
            {
                Id = fr.Id,
                FileName = fr.FileName,
                FileUrl = fr.FileUrl,
                FileKey = fr.FileKey,
                MimeType = fr.MimeType,
                Size = fr.Size
            })
            .ToListAsync();

        detail.Files = new List<SubmissionFileDto>(hwFiles.Count);
        foreach (var f in hwFiles)
        {
            detail.Files.Add(new SubmissionFileDto
            {
                Id = f.Id,
                FileName = f.FileName,
                FileUrl = f.FileUrl,
                ViewUrl = await _storage.PresignGetAsync(f.FileKey),
                MimeType = f.MimeType,
                Size = f.Size
            });
        }
        detail.FileCount = detail.Files.Count;

        var studentRows = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Student>((hs, s) => hs.StudentId == s.Id)
            .LeftJoin<Submission>((hs, s, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
            .Where((hs, s, sub) => hs.HomeworkId == id && hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
            .Select((hs, s, sub) => new HomeworkStudentDto
            {
                StudentId = s.Id,
                RealName = s.RealName,
                Status = hs.Status,
                Deadline = hs.Deadline,
                SubmissionId = sub.Id,
                Score = sub.Score,
                IsLate = SqlFunc.IsNull(sub.IsLate, false),
                CompletedTime = sub.SubmitTime,
                Remark = sub.Content
            })
            .ToListAsync();

        // 去重：同一学生若因历史数据出现多条未删 Submission，取最新一条
        detail.Students = studentRows
            .GroupBy(x => x.StudentId)
            .Select(g => g.OrderByDescending(x => x.CompletedTime ?? DateTime.MinValue)
                          .ThenByDescending(x => x.SubmissionId ?? 0)
                          .First())
            .ToList();

        var subIds = detail.Students
            .Where(x => x.SubmissionId.HasValue && x.SubmissionId.Value > 0)
            .Select(x => x.SubmissionId!.Value)
            .Distinct()
            .ToList();

        if (subIds.Count > 0)
        {
            var fbRows = await _homeworkFeedbackRepo.AsQueryable()
                .Where(f => subIds.Contains(f.SubmissionId) && f.TenantId == CurrentUser.TenantId && f.IsDeleted == false)
                .OrderByDescending(f => f.UpdatedTime)
                .OrderByDescending(f => f.CreatedTime)
                .Select(f => new
                {
                    f.SubmissionId,
                    f.HasFlower,
                    f.Score
                })
                .ToListAsync();

            var fbMap = fbRows
                .GroupBy(x => x.SubmissionId)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var st in detail.Students)
            {
                if (st.SubmissionId.HasValue && fbMap.TryGetValue(st.SubmissionId.Value, out var fb))
                {
                    st.HasFlower = fb.HasFlower;
                    if (!st.Score.HasValue && fb.Score.HasValue)
                    {
                        st.Score = fb.Score;
                    }
                }
            }
        }

        foreach (var st in detail.Students)
        {
            st.IsOffline = IsOfflineContent(st.Remark);
        }

        detail.StudentCount = detail.Students.Count;
        detail.SubmittedCount = detail.Students.Count(x => x.Status >= (int)HomeworkStudentStatus.Submitted);
        detail.ReviewedCount = detail.Students.Count(x => x.Status >= (int)HomeworkStudentStatus.Reviewed);
        detail.LateCount = detail.Students.Count(x => x.IsLate);

        // 学生/家长视角的完成状态 + 待父母确认徽标（教师端 viewerStudentId 为空，不回填）
        long? viewerStudentId = null;
        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            viewerStudentId = await _dataScope.ResolveScopedStudentIdAsync(studentIdParam);
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Student))
        {
            viewerStudentId = await _dataScope.RequireStudentIdAsync();
        }

        if (viewerStudentId.HasValue)
        {
            var own = detail.Students.FirstOrDefault(x => x.StudentId == viewerStudentId.Value);
            detail.Students = own is not null ? [own] : [];
            if (own is not null)
            {
                detail.MyStatus = own.Status;

                // 已提交时回显本人提交内容与附件（图片/视频/录音，ViewUrl 为带签名临时地址）
                if (own.SubmissionId.HasValue)
                {
                    var sub = await _submissionRepo.AsQueryable()
                        .Where(x => x.Id == own.SubmissionId.Value && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                        .FirstAsync();
                    if (sub is not null)
                    {
                        var fb = await _homeworkFeedbackRepo.AsQueryable()
                            .LeftJoin<Teacher>((f, t) => f.TeacherId == t.Id)
                            .Where((f, t) => f.SubmissionId == sub.Id && f.TenantId == CurrentUser.TenantId && f.IsDeleted == false)
                            .OrderByDescending((f, t) => f.UpdatedTime)
                            .OrderByDescending((f, t) => f.CreatedTime)
                            .Select((f, t) => new
                            {
                                f.Score,
                                f.Comment,
                                f.SignatureData,
                                f.HasFlower,
                                TeacherName = t.RealName,
                                ReviewedTime = f.UpdatedTime ?? f.CreatedTime
                            })
                            .FirstAsync();

                        detail.MySubmission = new SubmissionDto
                        {
                            Id = sub.Id,
                            HomeworkStudentId = sub.HomeworkStudentId,
                            StudentId = viewerStudentId.Value,
                            Content = sub.Content,
                            SubmitTime = sub.SubmitTime,
                            Status = sub.Status,
                            Score = sub.Score ?? fb?.Score,
                            IsLate = sub.IsLate,
                            Comment = fb?.Comment,
                            SignatureData = fb?.SignatureData,
                            HasFlower = fb?.HasFlower ?? false,
                            TeacherName = fb?.TeacherName,
                            ReviewedTime = fb?.ReviewedTime,
                            IsOffline = IsOfflineContent(sub.Content)
                        };

                        var myFiles = await _submissionFileRepo.AsQueryable()
                            .InnerJoin<FileResource>((sf, fr) => sf.FileId == fr.Id)
                            .Where((sf, fr) => sf.SubmissionId == sub.Id)
                            .OrderBy((sf, fr) => sf.SortNo)
                            .Select((sf, fr) => new
                            {
                                Id = fr.Id,
                                FileName = fr.FileName,
                                FileUrl = fr.FileUrl,
                                FileKey = fr.FileKey,
                                MimeType = fr.MimeType,
                                Size = fr.Size
                            })
                            .ToListAsync();

                        detail.MySubmission.Files = new List<SubmissionFileDto>(myFiles.Count);
                        foreach (var f in myFiles)
                        {
                            detail.MySubmission.Files.Add(new SubmissionFileDto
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
                }

                if (own.Status == (int)HomeworkStudentStatus.Pending)
                {
                    var hasPendingConfirm = await _parentConfirmationRepo.AsQueryable()
                        .AnyAsync(x => x.BizType == (int)ParentConfirmBizType.HomeworkComplete &&
                                       x.BizId == id && x.StudentId == viewerStudentId.Value &&
                                       x.Status == (int)ParentConfirmStatus.Pending &&
                                       x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
                    if (hasPendingConfirm)
                    {
                        detail.MyConfirmStatus = (int)ParentConfirmStatus.Pending;
                    }
                }
            }
        }

        return detail;
    }

    [Route("/api/homeworks")]
    [HttpPost]
    [OperationLog("Homework", "Create")]
    public async Task<long> CreateAsync([FromBody] HomeworkInput input)
    {
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            throw BusinessException.Forbidden("仅老师或管理员可布置作业");
        }

        var course = await _courseRepo.AsQueryable()
            .Where(x => x.Id == input.CourseId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.Param("课程不存在");

        var teacherId = isAdmin
            ? (CurrentUser.GetTeacherId() ?? course.TeacherId)
            : CurrentUser.RequireTeacherId();

        if (!isAdmin)
        {
            var isCourseOwner = course.TeacherId == teacherId || await _sqlSugarClient.Queryable<CourseTeacher>()
                .AnyAsync(ct => ct.CourseId == course.Id && ct.TeacherId == teacherId &&
                                ct.TenantId == CurrentUser.TenantId && ct.IsDeleted == false);
            if (!isCourseOwner)
            {
                throw BusinessException.Forbidden("无权为他人课程布置作业");
            }
        }

        // 指定了课次：校验课次存在、属于该课程、未被取消，并按**课次名单**布置
        // （针对本节课的作业）；未指定则按课程全体在读学生布置（原行为）
        List<long> studentIds;
        if (input.ScheduleId.HasValue)
        {
            var schedule = await _scheduleRepo.AsQueryable()
                .Where(x => x.Id == input.ScheduleId.Value && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .FirstAsync();
            if (schedule is null)
            {
                throw BusinessException.Param("课次不存在");
            }
            if (schedule.CourseId != input.CourseId)
            {
                throw BusinessException.Param("课次与课程不匹配");
            }
            if (schedule.Status == (int)ScheduleStatus.Cancelled)
            {
                throw BusinessException.Param("课次已取消，不能布置作业");
            }

            var hasExistingHomework = await _homeworkRepo.AsQueryable()
                .AnyAsync(x => x.ScheduleId == input.ScheduleId.Value &&
                               x.TenantId == CurrentUser.TenantId &&
                               x.IsDeleted == false);
            if (hasExistingHomework)
            {
                throw new BusinessException(ErrorCode.AlreadyExists, "该课次已布置过作业，请直接编辑现有作业");
            }

            studentIds = await _scheduleStudentRepo.AsQueryable()
                .Where(x => x.ScheduleId == input.ScheduleId.Value && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.StudentId)
                .ToListAsync();

            if (studentIds.Count == 0)
            {
                // 课次名单为空（排课时未带学生）：不允许静默发布一个没人收到的作业
                throw BusinessException.Param("该课次没有学生，无法布置作业");
            }
        }
        else
        {
            studentIds = await _courseStudentRepo.AsQueryable()
                .Where(x => x.CourseId == input.CourseId && x.TenantId == CurrentUser.TenantId &&
                            x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
                .Select(x => x.StudentId)
                .ToListAsync();
        }

        // 老师在「发给谁」里取消勾选的人：从本次布置名单里剔除，不建 HomeworkStudent、不发通知。
        // 允许剔到 0（后续 assign 还能补名单外学员），但课次名单本身为空仍在上面的分支拦住。
        if (input.ExcludeStudentIds.Count > 0)
        {
            var excluded = input.ExcludeStudentIds.ToHashSet();
            studentIds = studentIds.Where(x => !excluded.Contains(x)).ToList();
        }

        var entity = new Homework
        {
            TeacherId = teacherId,
            CourseId = input.CourseId,
            ScheduleId = input.ScheduleId,
            Title = input.Title,
            Content = input.Content,
            Deadline = input.Deadline,
            ScoreEnabled = input.ScoreEnabled,
            MaxScore = input.MaxScore,
            Status = (int)HomeworkStatus.Published
        };
        CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

        var id = await _homeworkRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();

        if (input.FileIds is { Count: > 0 })
        {
            await ReplaceHomeworkFilesAsync(id, input.FileIds);
        }

        // 布置并推送通知：学生本人收「新作业提醒」，其绑定父母各收一条「孩子有新作业」。
        // 按课次布置只给本节课名单（含未选课程花名册的共用学生）；按课程布置给全部在读学生。
        if (studentIds.Count > 0)
        {
            await AssignToStudentsAsync(id, studentIds, input.Deadline);
        }

        return id;
    }

    /// <summary>
    /// 布置给学生并推送通知：学生本人收「新作业提醒」，其绑定父母各收一条「孩子有新作业」。
    /// </summary>
    private async Task<int> AssignToStudentsAsync(long homeworkId, List<long> studentIds, DateTime? deadline)
    {
        var homework = await _homeworkRepo.AsQueryable()
            .Where(x => x.Id == homeworkId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("作业不存在");

        var exists = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.HomeworkId == homeworkId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.StudentId)
            .ToListAsync();

        var toAdd = studentIds.Distinct().Except(exists).ToList();
        if (toAdd.Count == 0)
        {
            return 0;
        }

        var rows = toAdd.Select(studentId =>
        {
            var row = new HomeworkStudent
            {
                HomeworkId = homeworkId,
                StudentId = studentId,
                Status = (int)HomeworkStudentStatus.Pending,
                Deadline = deadline ?? homework.Deadline
            };
            CurrentUser.FillCreate(row, CurrentUser.TenantId, CurrentUser.UserId);
            return row;
        }).ToArray();

        await _homeworkStudentRepo.Insertable(rows).ExecuteCommandAsync();

        var studentUsers = await _studentRepo.AsQueryable()
            .Where(x => toAdd.Contains(x.Id) && x.TenantId == CurrentUser.TenantId)
            .Select(x => new { x.Id, x.UserId })
            .ToListAsync();

        // 学生端通知
        var studentUserIds = studentUsers.Where(x => x.UserId.HasValue).Select(x => x.UserId!.Value).Distinct().ToList();
        await _messageWriter.SendToManyAsync(
            CurrentUser.TenantId,
            studentUserIds,
            MessageType.Homework,
            "新作业提醒",
            $"老师布置了新作业：{homework.Title}",
            RelatedType.Homework,
            homeworkId);

        // 家长端通知（父母确认/提醒需求一：发布后自动推送到家长）
        var parentUsers = await _parentLookup.GetParentUserIdsAsync(toAdd);
        var allParentUserIds = parentUsers.Values.SelectMany(x => x).Distinct().ToList();
        if (allParentUserIds.Count > 0)
        {
            await _messageWriter.SendToManyAsync(
                CurrentUser.TenantId,
                allParentUserIds,
                MessageType.Homework,
                "孩子有新作业",
                $"孩子有新作业：{homework.Title}",
                RelatedType.Homework,
                homeworkId);
        }

        // 教师端通知
        var teacherInfo = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == homework.TeacherId && x.TenantId == CurrentUser.TenantId)
            .Select(x => new { x.UserId, x.RealName })
            .FirstAsync();
        var teacherUserId = teacherInfo?.UserId ?? 0;
        if (teacherUserId > 0)
        {
            await _messageWriter.SendAsync(
                CurrentUser.TenantId,
                teacherUserId,
                MessageType.Homework,
                "作业布置成功",
                $"已向 {toAdd.Count} 名学生布置作业：《{homework.Title}》",
                RelatedType.Homework,
                homeworkId);
        }

        // 微信订阅消息：作业布置（学生 + 家长 + 老师）
        var assignWxUsers = studentUserIds.Concat(allParentUserIds).ToList();
        if (teacherUserId > 0) assignWxUsers.Add(teacherUserId);
        var effectiveDeadline = (deadline ?? homework.Deadline ?? DateTime.UtcNow.AddDays(1)).AddHours(8);
        var assignWxData = new Dictionary<string, object>
        {
            ["thing1"] = WeChatTemplateValue.Thing(homework.Title, "新作业"),
            ["time5"] = WeChatTemplateValue.Time(effectiveDeadline),
            ["thing18"] = WeChatTemplateValue.Thing(teacherInfo?.RealName, "任课老师"),
            ["thing6"] = WeChatTemplateValue.Thing("请按时完成并提交")
        };
        await _messageWriter.SendWeChatSubscribeAsync(
            CurrentUser.TenantId,
            assignWxUsers,
            AppConstants.TemplateCode.HomeworkAssigned,
            assignWxData,
            page: $"pages/hw-detail/hw-detail?id={homeworkId}");

        return toAdd.Count;
    }

    [Route("/api/homeworks/{id:long}")]
    [HttpPut]
    [OperationLog("Homework", "Update")]
    public async Task<long> UpdateHomeworkAsync(long id, [FromBody] HomeworkInput input)
    {
        var entity = await GetOwnedAsync(id, requireManager: true);

        var courseExists = await _courseRepo.AsQueryable()
            .AnyAsync(x => x.Id == input.CourseId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
        if (!courseExists)
        {
            throw BusinessException.Param("课程不存在");
        }

        if (input.ScheduleId.HasValue)
        {
            var scheduleValid = await _scheduleRepo.AsQueryable()
                .AnyAsync(x => x.Id == input.ScheduleId.Value && x.CourseId == input.CourseId &&
                               x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                               x.Status != (int)ScheduleStatus.Cancelled);
            if (!scheduleValid)
            {
                throw BusinessException.Param("关联课次不存在或已取消");
            }
        }

        var oldDeadline = entity.Deadline;
        entity.Title = input.Title;
        entity.Content = input.Content;
        entity.CourseId = input.CourseId;
        entity.ScheduleId = input.ScheduleId;
        entity.Deadline = input.Deadline;
        entity.ScoreEnabled = input.ScoreEnabled;
        entity.MaxScore = input.MaxScore;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _homeworkRepo.Updateable(entity).ExecuteCommandAsync();

        if (input.FileIds is not null)
        {
            await ReplaceHomeworkFilesAsync(id, input.FileIds);
        }

        if (oldDeadline != input.Deadline)
        {
            await _homeworkStudentRepo.Updateable()
                .SetColumns(x => x.Deadline == input.Deadline)
                .Where(x => x.HomeworkId == id && x.TenantId == CurrentUser.TenantId &&
                            x.IsDeleted == false && x.Status == (int)HomeworkStudentStatus.Pending)
                .ExecuteCommandAsync();
        }

        return id;
    }

    /// <summary>布置作业给学生（doc 26）—— 通知口径与「按课程发布」一致（含家长端）</summary>
    [Route("/api/homeworks/{id:long}/assign")]
    [HttpPost]
    [OperationLog("Homework", "Assign")]
    public async Task<int> AssignAsync(long id, [FromBody] AssignInput input)
    {
        await GetOwnedAsync(id, requireManager: true);

        if (input.StudentIds.Count == 0)
        {
            throw BusinessException.Param("请选择学生");
        }

        return await AssignToStudentsAsync(id, input.StudentIds, input.Deadline);
    }

    /// <summary>批改作业（doc 26）</summary>
    /// <summary>
    /// 删除作业（2026-10-16 用户需求：老师可删除本次布置的作业）。
    /// 仅布置该作业的老师本人或管理员可删；整链软删：作业、名单、提交、附件关系、批改反馈。
    /// </summary>
    [Route("/api/homeworks/{id:long}")]
    [HttpDelete]
    [OperationLog("Homework", "Delete")]
    public async Task<bool> DeleteAsync(long id)
    {
        var homework = await GetOwnedAsync(id, requireManager: true);

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            // 名单
            await _homeworkStudentRepo.Updateable()
                .SetColumns(x => new HomeworkStudent { IsDeleted = true, UpdatedTime = DateTime.UtcNow, UpdatedUserId = CurrentUser.UserId })
                .Where(x => x.HomeworkId == id && x.TenantId == CurrentUser.TenantId)
                .ExecuteCommandAsync();

            // 提交 + 附件关系 + 批改反馈：Submission 通过 HomeworkStudentId 关联
            var hsIds = await _homeworkStudentRepo.AsQueryable()
                .Where(x => x.HomeworkId == id && x.TenantId == CurrentUser.TenantId)
                .Select(x => x.Id)
                .ToListAsync();

            if (hsIds.Count > 0)
            {
                await _submissionRepo.Updateable()
                    .SetColumns(x => new Submission { IsDeleted = true, UpdatedTime = DateTime.UtcNow, UpdatedUserId = CurrentUser.UserId })
                    .Where(x => hsIds.Contains(x.HomeworkStudentId) && x.TenantId == CurrentUser.TenantId)
                    .ExecuteCommandAsync();

                var subIds = await _submissionRepo.AsQueryable()
                    .Where(x => hsIds.Contains(x.HomeworkStudentId) && x.TenantId == CurrentUser.TenantId)
                    .Select(x => x.Id)
                    .ToListAsync();
                if (subIds.Count > 0)
                {
                    await _submissionFileRepo.Updateable()
                        .SetColumns(x => new SubmissionFile { IsDeleted = true, UpdatedTime = DateTime.UtcNow, UpdatedUserId = CurrentUser.UserId })
                        .Where(x => subIds.Contains(x.SubmissionId) && x.TenantId == CurrentUser.TenantId)
                        .ExecuteCommandAsync();

                    await _homeworkFeedbackRepo.Updateable()
                        .SetColumns(x => new HomeworkFeedback { IsDeleted = true, UpdatedTime = DateTime.UtcNow, UpdatedUserId = CurrentUser.UserId })
                        .Where(x => subIds.Contains(x.SubmissionId) && x.TenantId == CurrentUser.TenantId)
                        .ExecuteCommandAsync();
                }
            }

            // 同步软删该作业未处理的父母确认单，避免孤儿确认单阻塞
            await _parentConfirmationRepo.Updateable()
                .SetColumns(x => new ParentConfirmation { IsDeleted = true, UpdatedTime = DateTime.UtcNow, UpdatedUserId = CurrentUser.UserId })
                .Where(x => x.BizType == (int)ParentConfirmBizType.HomeworkComplete && x.BizId == id &&
                            x.TenantId == CurrentUser.TenantId && x.Status == (int)ParentConfirmStatus.Pending)
                .ExecuteCommandAsync();

            // 作业本体
            homework.IsDeleted = true;
            CurrentUser.FillUpdate(homework, CurrentUser.UserId);
            await _homeworkRepo.Updateable(homework)
                .UpdateColumns(x => new { x.IsDeleted, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        return true;
    }

    /// <summary>
    /// 学生/家长的作业列表（2026-09 需求二）：
    /// - 返回该学生**全部**已布置作业（含已完成），前端按「未完成 / 已完成」两个状态页签展示；
    /// - 家长必须传 studentId（当前选中的孩子），且只能查自己绑定的孩子。
    /// </summary>
    [Route("/api/homeworks/todo")]
    [HttpGet]
    public async Task<PagedResult<HomeworkListDto>> GetMyTodoAsync([FromQuery] PagedRequest query, [FromQuery] long? studentId = null)
    {
        long targetStudentId;
        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            targetStudentId = await _dataScope.ResolveScopedStudentIdAsync(studentId);
        }
        else
        {
            targetStudentId = await _dataScope.RequireStudentIdAsync();
        }

        RefAsync<int> total = 0;

        var rawItems = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .InnerJoin<Course>((hs, h, c) => h.CourseId == c.Id)
            .Where((hs, h, c) => hs.StudentId == targetStudentId &&
                                 hs.TenantId == CurrentUser.TenantId &&
                                 hs.IsDeleted == false &&
                                 h.IsDeleted == false)
            .OrderBy((hs, h, c) => hs.Deadline)
            .OrderByDescending((hs, h, c) => h.CreatedTime)
            .Select((hs, h, c) => new
            {
                HomeworkStudentId = hs.Id,
                h.Id,
                h.Title,
                h.Content,
                h.CourseId,
                c.CourseName,
                h.ScheduleId,
                h.TeacherId,
                Deadline = hs.Deadline ?? h.Deadline,
                h.ScoreEnabled,
                h.MaxScore,
                h.Status,
                h.CreatedTime,
                MyStatus = hs.Status
            })
            .ToPageListAsync(query.Page, query.Take, total);

        var items = rawItems.Select(x => new HomeworkListDto
        {
            Id = x.Id,
            Title = x.Title,
            ContentPreview = CleanPreviewText(x.Content),
            CourseId = x.CourseId,
            CourseName = x.CourseName,
            ScheduleId = x.ScheduleId,
            Deadline = x.Deadline,
            ScoreEnabled = x.ScoreEnabled,
            MaxScore = x.MaxScore,
            Status = x.Status,
            CreatedTime = x.CreatedTime,
            MyStatus = x.MyStatus
        }).ToList();

        if (items.Count > 0)
        {
            var homeworkIds = items.Select(x => x.Id).Distinct().ToList();
            var hsIds = rawItems.Select(x => x.HomeworkStudentId).Distinct().ToList();

            // 批量 1：示范资料附件数
            var fileCounts = await _homeworkFileRepo.AsQueryable()
                .Where(hf => homeworkIds.Contains(hf.HomeworkId) &&
                             hf.TenantId == CurrentUser.TenantId &&
                             hf.IsDeleted == false)
                .GroupBy(hf => hf.HomeworkId)
                .Select(hf => new { HomeworkId = hf.HomeworkId, Cnt = SqlFunc.AggregateCount(hf.Id) })
                .ToListAsync();
            var fileCountMap = fileCounts.ToDictionary(x => x.HomeworkId, x => x.Cnt);

            // 批量 2：布置老师姓名
            var teacherIds = rawItems.Select(x => x.TeacherId).Where(x => x > 0).Distinct().ToList();
            var teacherNameMap = new Dictionary<long, string>();
            if (teacherIds.Count > 0)
            {
                var teachers = await _teacherRepo.AsQueryable()
                    .Where(t => teacherIds.Contains(t.Id) && t.TenantId == CurrentUser.TenantId)
                    .Select(t => new { t.Id, t.RealName })
                    .ToListAsync();
                teacherNameMap = teachers.ToDictionary(x => x.Id, x => x.RealName);
            }

            await FillScheduleInfoAsync(items);

            // 批量 3：本人提交记录（按 HomeworkStudentId 取最新一条）
            var submissions = await _submissionRepo.AsQueryable()
                .Where(s => hsIds.Contains(s.HomeworkStudentId) &&
                            s.TenantId == CurrentUser.TenantId &&
                            s.IsDeleted == false)
                .Select(s => new { s.Id, s.HomeworkStudentId, s.SubmitTime, s.IsLate, s.Score })
                .ToListAsync();
            var subByHsId = submissions
                .GroupBy(s => s.HomeworkStudentId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.SubmitTime).ThenByDescending(s => s.Id).First());

            // 批量 4：最新批阅反馈（按 SubmissionId 分组取最新一条，防 1:N 重复键 500）
            var subIds = subByHsId.Values.Select(s => s.Id).Distinct().ToList();
            var fbBySubId = new Dictionary<long, (decimal? Score, bool HasFlower, string? Comment, DateTime ReviewedTime, string? TeacherName)>();
            if (subIds.Count > 0)
            {
                var feedbacks = await _homeworkFeedbackRepo.AsQueryable()
                    .LeftJoin<Teacher>((f, t) => f.TeacherId == t.Id)
                    .Where((f, t) => subIds.Contains(f.SubmissionId) &&
                                     f.TenantId == CurrentUser.TenantId &&
                                     f.IsDeleted == false)
                    .Select((f, t) => new
                    {
                        f.Id,
                        f.SubmissionId,
                        f.Score,
                        f.HasFlower,
                        f.Comment,
                        ReviewedTime = f.UpdatedTime ?? f.CreatedTime,
                        TeacherName = t.RealName
                    })
                    .ToListAsync();

                fbBySubId = feedbacks
                    .GroupBy(f => f.SubmissionId)
                    .ToDictionary(
                        g => g.Key,
                        g =>
                        {
                            var latest = g.OrderByDescending(f => f.ReviewedTime).ThenByDescending(f => f.Id).First();
                            return (latest.Score, latest.HasFlower, latest.Comment, latest.ReviewedTime, (string?)latest.TeacherName);
                        });
            }

            for (var i = 0; i < items.Count; i++)
            {
                var raw = rawItems[i];
                var item = items[i];
                if (fileCountMap.TryGetValue(item.Id, out var fc))
                {
                    item.FileCount = fc;
                }
                if (teacherNameMap.TryGetValue(raw.TeacherId, out var tname))
                {
                    item.TeacherName = tname;
                }
                if (subByHsId.TryGetValue(raw.HomeworkStudentId, out var sub))
                {
                    item.MySubmitTime = sub.SubmitTime;
                    item.MyIsLate = sub.IsLate;
                    item.MyScore = sub.Score;

                    if (fbBySubId.TryGetValue(sub.Id, out var fb))
                    {
                        item.MyScore ??= fb.Score;
                        item.MyHasFlower = fb.HasFlower;
                        item.MyComment = CleanPreviewText(fb.Comment);
                        item.MyReviewedTime = fb.ReviewedTime;
                        item.MyTeacherName = fb.TeacherName ?? item.TeacherName;
                    }
                }
            }
        }

        // 待父母确认的作业完成申请：列表里直接显示「待父母确认」徽标
        var pendingIds = items.Where(x => x.MyStatus == (int)HomeworkStudentStatus.Pending).Select(x => x.Id).ToList();
        if (pendingIds.Count > 0)
        {
            var confirmRows = await _parentConfirmationRepo.AsQueryable()
                .Where(x => pendingIds.Contains(x.BizId) &&
                            x.BizType == (int)ParentConfirmBizType.HomeworkComplete &&
                            x.StudentId == targetStudentId &&
                            x.Status == (int)ParentConfirmStatus.Pending &&
                            x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.BizId)
                .ToListAsync();

            foreach (var item in items.Where(x => confirmRows.Contains(x.Id)))
            {
                item.MyConfirmStatus = (int)ParentConfirmStatus.Pending;
            }
        }

        return new PagedResult<HomeworkListDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [NonAction]
    public Task<Homework> GetOwnedAsync(long id) => GetOwnedAsync(id, requireManager: false);

    [NonAction]
    private async Task<Homework> GetOwnedAsync(long id, bool requireManager)
    {
        var entity = await _homeworkRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("作业不存在");

        var isAdmin = CurrentUser.IsAdmin;
        if (requireManager && !isAdmin && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            throw BusinessException.Forbidden("仅老师或管理员可操作该作业");
        }

        if (!isAdmin)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
            {
                var teacherId = CurrentUser.RequireTeacherId();
                var isOwner = entity.TeacherId == teacherId || await _sqlSugarClient.Queryable<CourseTeacher>()
                    .AnyAsync(ct => ct.CourseId == entity.CourseId && ct.TeacherId == teacherId &&
                                    ct.TenantId == CurrentUser.TenantId && ct.IsDeleted == false);
                if (!isOwner)
                {
                    throw BusinessException.Forbidden("无权访问该作业");
                }
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                var assigned = childIds.Count > 0 && await _homeworkStudentRepo.AsQueryable()
                    .AnyAsync(hs => hs.HomeworkId == entity.Id && childIds.Contains(hs.StudentId) &&
                                    hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false);
                if (!assigned)
                {
                    throw BusinessException.Forbidden("无权访问该作业");
                }
            }
            else
            {
                var selfId = await _dataScope.RequireStudentIdAsync();
                var assigned = await _homeworkStudentRepo.AsQueryable()
                    .AnyAsync(hs => hs.HomeworkId == entity.Id && hs.StudentId == selfId &&
                                    hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false);
                if (!assigned)
                {
                    throw BusinessException.Forbidden("无权访问该作业");
                }
            }
        }

        return entity;
    }

    

    /// <summary>
    /// 提交作业（doc 26）：校验归属 / 学生身份 / 截止时间 → 创建或更新 Submission
    /// → 同步附件 → 更新 HomeworkStudent.Status → 推送站内信。返回 Submission.Id。
    ///
    /// 与 CompleteAsync 的区别：提交是「线上交作业」（可带内容与附件），完成是「线下做完」
    /// （仅备注、且学生操作需父母确认）。两者写的是同一张 Submission 表。
    /// </summary>
    [Route("/api/homeworks/{id:long}/submit")]
    [HttpPost]
    [OperationLog("Homework", "Submit")]
    public async Task<long> SubmitAsync(long id, [FromBody] SubmitInput input)
    {
        var homeworkId = id;
        // 提交主体：学生本人；家长可代孩子提交（2026-10-16 用户需求：有的学生没有手机，
        // 作业由家长账号代交）——但只能给自己绑定的孩子交，防越权
        long studentId;
        if (CurrentUser.IsInRole(AppConstants.Role.Student))
        {
            studentId = await _dataScope.RequireStudentIdAsync();
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            studentId = await _dataScope.ResolveScopedStudentIdAsync(input.StudentId);
        }
        else
        {
            throw BusinessException.Forbidden("仅学生或家长可提交作业");
        }

        var homework = await GetOwnedAsync(homeworkId);

        var homeworkStudent = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.HomeworkId == homeworkId && x.StudentId == studentId &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw new BusinessException(ErrorCode.HomeworkNotAssigned, "作业未分配给当前学生");

        if (homeworkStudent.Status == (int)HomeworkStudentStatus.Reviewed)
        {
            throw BusinessException.StatusInvalid("该作业已批改，无法重新提交");
        }

        var now = DateTime.UtcNow;
        var deadline = homeworkStudent.Deadline ?? homework.Deadline;
        var isLate = deadline.HasValue && now > deadline.Value;

        // 仅当作业已被老师关闭（Closed）时禁止提交；超期未关闭允许补交并标记 IsLate = true
        if (homework.Status == (int)HomeworkStatus.Closed)
        {
            throw new BusinessException(ErrorCode.HomeworkClosed, "作业已关闭，无法提交");
        }

        // 允许重复提交（doc 26「创建/更新 Submission」）：覆盖内容与附件，不新增第二条
        var submission = await _submissionRepo.AsQueryable()
            .Where(x => x.HomeworkStudentId == homeworkStudent.Id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        var isNew = submission is null;
        if (submission is null)
        {
            submission = new Submission
            {
                HomeworkStudentId = homeworkStudent.Id,
                Status = (int)SubmissionStatus.Submitted,
                IsLate = isLate,
                SubmitTime = now,
                Content = input.Content
            };
            CurrentUser.FillCreate(submission, CurrentUser.TenantId, CurrentUser.UserId);
        }
        else
        {
            submission.Status = (int)SubmissionStatus.Submitted;
            submission.IsLate = isLate;
            submission.SubmitTime = now;
            submission.Content = input.Content;
            CurrentUser.FillUpdate(submission, CurrentUser.UserId);
        }

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            if (isNew)
            {
                submission.Id = await _submissionRepo.Insertable(submission).ExecuteReturnBigIdentityAsync();
            }
            else
            {
                await _submissionRepo.Updateable(submission)
                    .UpdateColumns(x => new
                    {
                        x.Content, x.Status, x.SubmitTime, x.IsLate, x.UpdatedTime, x.UpdatedUserId
                    })
                    .ExecuteCommandAsync();
            }

            await SyncSubmissionFilesAsync(submission.Id, studentId, input.FileIds);

            await _homeworkStudentRepo.Updateable()
                .SetColumns(x => x.Status == (int)HomeworkStudentStatus.Submitted)
                .Where(x => x.Id == homeworkStudent.Id)
                .ExecuteCommandAsync();
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        // 通知教师（待批改）、学生本人与绑定家长，通知口径与「完成」链路保持一致
        var studentName = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.RealName)
            .FirstAsync();

        var teacherUserId = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == homework.TeacherId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.UserId)
            .FirstAsync();

        if (teacherUserId != 0)
        {
            await _messageWriter.SendAsync(
                CurrentUser.TenantId,
                teacherUserId,
                MessageType.Homework,
                "作业已提交",
                $"{studentName} 提交了《{homework.Title}》，待批改",
                RelatedType.Homework,
                homeworkId);
        }

        await _messageWriter.SendToStudentAsync(
            CurrentUser.TenantId,
            studentId,
            MessageType.Homework,
            "作业已提交",
            $"《{homework.Title}》已提交",
            RelatedType.Homework,
            homeworkId);

        var parentUserIds = await _parentLookup.GetParentUserIdsAsync(studentId);
        if (parentUserIds.Count > 0)
        {
            await _messageWriter.SendToManyAsync(
                CurrentUser.TenantId,
                parentUserIds,
                MessageType.Homework,
                "孩子已提交作业",
                $"孩子提交了《{homework.Title}》，请留意",
                RelatedType.Homework,
                homeworkId);
        }

        return submission.Id;
    }

    /// <summary>同步提交附件（doc 26）：整体覆盖，允许本人、学生本人或该提交原有附件</summary>
    private async Task SyncSubmissionFilesAsync(long submissionId, long studentId, List<long> fileIds)
    {
        var existingFileIds = await _submissionFileRepo.AsQueryable()
            .Where(x => x.SubmissionId == submissionId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.FileId)
            .ToListAsync();

        await _submissionFileRepo.Deleteable()
            .Where(x => x.SubmissionId == submissionId && x.TenantId == CurrentUser.TenantId)
            .ExecuteCommandAsync();

        var ids = fileIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var allowedOwners = new List<long> { CurrentUser.UserId };
        var studentUserId = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.UserId)
            .FirstAsync();
        if (studentUserId.HasValue && !allowedOwners.Contains(studentUserId.Value))
        {
            allowedOwners.Add(studentUserId.Value);
        }

        var validCount = await _fileResourceRepo.AsQueryable()
            .Where(x => ids.Contains(x.Id) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                        (allowedOwners.Contains(x.OwnerUserId) || existingFileIds.Contains(x.Id)))
            .CountAsync();

        if (validCount != ids.Count)
        {
            throw BusinessException.Param("附件不存在或不属于当前账号");
        }

        var rows = ids.Select((fileId, index) =>
        {
            var row = new SubmissionFile
            {
                SubmissionId = submissionId,
                FileId = fileId,
                SortNo = index
            };
            CurrentUser.FillCreate(row, CurrentUser.TenantId, CurrentUser.UserId);
            return row;
        }).ToArray();

        await _submissionFileRepo.Insertable(rows).ExecuteCommandAsync();
    }

    /// <summary>
    /// 标记作业完成（2026-09 需求二 / 三）：
    /// - 学生或家长均可操作；线下完成，仅选填备注，无上传、无其他操作；
    /// - 学生本人操作且已绑定父母 → 先建父母确认单（Pending），父母同意后才真正完成并通知教师；
    /// - 家长代点 / 未绑定父母 → 直接完成并通知教师。
    /// </summary>
    [Route("/api/homeworks/{id:long}/complete")]
    [HttpPost]
    [OperationLog("Homework", "Complete")]
    public async Task<CompleteResultDto> CompleteAsync(long id, [FromBody] HomeworkCompleteInput input)
    {
        var homeworkId = id;
        long studentId;
        var byParent = false;

        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            studentId = await _dataScope.ResolveScopedStudentIdAsync(input.StudentId);
            byParent = true;
        }
        else if (CurrentUser.IsInRole(AppConstants.Role.Student))
        {
            if (input.StudentId.HasValue && input.StudentId.Value != CurrentUser.StudentId)
            {
                throw BusinessException.Forbidden("不能为其他学生标记作业完成");
            }

            studentId = await _dataScope.RequireStudentIdAsync();
        }
        else
        {
            throw BusinessException.Forbidden("仅学生或家长可标记作业完成");
        }

        var homework = await GetOwnedAsync(homeworkId);

        var homeworkStudent = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.HomeworkId == homeworkId && x.StudentId == studentId &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw new BusinessException(ErrorCode.HomeworkNotAssigned, "作业未分配给当前学生");

        if (homework.Status == (int)HomeworkStatus.Closed)
        {
            throw BusinessException.StatusInvalid("作业已截止");
        }

        if (homeworkStudent.Status >= (int)HomeworkStudentStatus.Submitted)
        {
            throw BusinessException.StatusInvalid("该作业已完成，无需重复操作");
        }

        // 学生本人操作且绑定了父母 → 走父母确认；家长代点 / 未绑定父母 → 直达教师端
        if (!byParent)
        {
            var parentUserIds = await _parentLookup.GetParentUserIdsAsync(studentId);
            if (parentUserIds.Count > 0)
            {
                var confirmation = await GetOrCreateHomeworkConfirmationAsync(
                    studentId, homeworkId, homework.Title, input.Remark, parentUserIds);

                return new CompleteResultDto
                {
                    Completed = false,
                    ConfirmationId = confirmation.Id,
                    Message = "已提交父母确认，父母同意后生效"
                };
            }
        }

        await InternalCompleteAsync(studentId, homeworkId, input.Remark, byParent);

        return new CompleteResultDto
        {
            Completed = true,
            Message = byParent ? "已完成" : "已完成，已通知老师"
        };
    }

    /// <summary>查/建「作业完成」父母确认单（同业务同学生只允许一张 Pending，幂等）</summary>
    private async Task<ParentConfirmation> GetOrCreateHomeworkConfirmationAsync(
        long studentId, long homeworkId, string homeworkTitle, string? remark, List<long> parentUserIds)
    {
        var pending = await _parentConfirmationRepo.AsQueryable()
            .Where(x => x.BizType == (int)ParentConfirmBizType.HomeworkComplete &&
                        x.BizId == homeworkId && x.StudentId == studentId &&
                        x.Status == (int)ParentConfirmStatus.Pending &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        if (pending is not null)
        {
            return pending;
        }

        var studentName = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.RealName)
            .FirstAsync();

        pending = new ParentConfirmation
        {
            StudentId = studentId,
            ApplicantId = CurrentUser.UserId,
            BizType = (int)ParentConfirmBizType.HomeworkComplete,
            BizId = homeworkId,
            Summary = $"{studentName} 申请确认完成《{homeworkTitle}》",
            Payload = remark,
            Status = (int)ParentConfirmStatus.Pending
        };
        CurrentUser.FillCreate(pending, CurrentUser.TenantId, CurrentUser.UserId);
        pending.Id = await _parentConfirmationRepo.Insertable(pending).ExecuteReturnBigIdentityAsync();

        await _messageWriter.SendToManyAsync(
            CurrentUser.TenantId,
            parentUserIds,
            MessageType.Homework,
            "待确认：作业完成",
            $"{pending.Summary}，请到「确认中心」处理",
            RelatedType.Homework,
            homeworkId);

        return pending;
    }

    /// <summary>
    /// 真正落「完成」：写 Submission（Content = 备注）+ 置 Submitted + 通知教师与学生。
    /// 供 CompleteAsync 与父母确认通过后（ParentConfirmationService）调用。
    /// </summary>
    [NonAction]
    public async Task InternalCompleteAsync(long studentId, long homeworkId, string? remark, bool byParent)
    {
        var homework = await GetOwnedAsync(homeworkId);

        var homeworkStudent = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.HomeworkId == homeworkId && x.StudentId == studentId &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw new BusinessException(ErrorCode.HomeworkNotAssigned, "作业未分配给当前学生");

        // 幂等：确认单处理与学生重复点击并发时的双保险
        if (homeworkStudent.Status >= (int)HomeworkStudentStatus.Submitted)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var deadline = homeworkStudent.Deadline ?? homework.Deadline;
        var isLate = deadline.HasValue && now > deadline.Value;

        var submission = await _submissionRepo.AsQueryable()
            .Where(x => x.HomeworkStudentId == homeworkStudent.Id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        var isNew = submission is null;
        if (submission is null)
        {
            submission = new Submission
            {
                HomeworkStudentId = homeworkStudent.Id,
                Status = (int)SubmissionStatus.Submitted,
                IsLate = isLate,
                SubmitTime = now,
                Content = remark
            };
            CurrentUser.FillCreate(submission, CurrentUser.TenantId, CurrentUser.UserId);
        }
        else
        {
            submission.SubmitTime = now;
            submission.IsLate = isLate;
            submission.Content = remark;
            CurrentUser.FillUpdate(submission, CurrentUser.UserId);
        }

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            if (isNew)
            {
                await _submissionRepo.Insertable(submission).ExecuteCommandAsync();
            }
            else
            {
                await _submissionRepo.Updateable(submission)
                    .UpdateColumns(x => new
                    {
                        x.Content, x.SubmitTime, x.IsLate, x.UpdatedTime, x.UpdatedUserId
                    })
                    .ExecuteCommandAsync();
            }

            await _homeworkStudentRepo.Updateable()
                .SetColumns(x => x.Status == (int)HomeworkStudentStatus.Submitted)
                .Where(x => x.Id == homeworkStudent.Id)
                .ExecuteCommandAsync();
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        // 通知教师（父母确认通过 / 未绑定父母直达，都在这一步到达教师端）
        var studentName = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.RealName)
            .FirstAsync();

        var teacherUserId = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == homework.TeacherId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.UserId)
            .FirstAsync();

        if (teacherUserId != 0)
        {
            await _messageWriter.SendAsync(
                CurrentUser.TenantId,
                teacherUserId,
                MessageType.Homework,
                "作业已完成",
                $"{studentName} 已完成《{homework.Title}》{(string.IsNullOrWhiteSpace(remark) ? string.Empty : $"，备注：{remark}")}",
                RelatedType.Homework,
                homeworkId);
        }

        // 通知学生本人（学生操作时是「完成已记录」；父母代点时让学生知情）
        await _messageWriter.SendToStudentAsync(
            CurrentUser.TenantId,
            studentId,
            MessageType.Homework,
            byParent ? "作业已由家长标记完成" : "作业完成已记录",
            $"《{homework.Title}》已完成",
            RelatedType.Homework,
            homeworkId);
    }

    /// <summary>当前账号是否为该学生的绑定家长（家长链路专用校验）</summary>
    [Route("/api/homeworks/{id:long}/submissions")]
    [HttpGet]
    public async Task<List<SubmissionDto>> GetSubmissionsAsync(long id)
    {
        var homeworkId = id;
        await GetOwnedAsync(homeworkId);

        var stmt = _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Student>((hs, s) => hs.StudentId == s.Id)
            .LeftJoin<Submission>((hs, s, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
            .LeftJoin<HomeworkFeedback>((hs, s, sub, f) => f.SubmissionId == sub.Id && f.IsDeleted == false)
            .LeftJoin<Teacher>((hs, s, sub, f, t) => f.TeacherId == t.Id)
            .Where((hs, s, sub, f, t) => hs.HomeworkId == homeworkId && hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false);

        var isAdminOrTeacher = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) || CurrentUser.IsInRole(AppConstants.Role.Teacher);
        if (!isAdminOrTeacher)
        {
            if (CurrentUser.IsInRole(AppConstants.Role.Student) && CurrentUser.StudentId.HasValue)
            {
                var sid = CurrentUser.StudentId.Value;
                stmt = stmt.Where((hs, s, sub, f, t) => hs.StudentId == sid);
            }
            else if (CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                var childIds = await _dataScope.GetMyChildIdsAsync();
                stmt = childIds.Count == 0
                    ? stmt.Where((hs, s, sub, f, t) => false)
                    : stmt.Where((hs, s, sub, f, t) => childIds.Contains(hs.StudentId));
            }
            else
            {
                stmt = stmt.Where((hs, s, sub, f, t) => false);
            }
        }

        var rows = await stmt
            .OrderByDescending((hs, s, sub, f, t) => sub.SubmitTime)
            .Select((hs, s, sub, f, t) => new SubmissionDto
            {
                Id = sub.Id,
                HomeworkStudentId = hs.Id,
                StudentId = s.Id,
                StudentName = s.RealName,
                Content = sub.Content,
                SubmitTime = sub.SubmitTime,
                Status = sub.Status,
                Score = sub.Score,
                IsLate = sub.IsLate,
                Comment = f.Comment,
                SignatureData = f.SignatureData,
                HasFlower = SqlFunc.IsNull(f.HasFlower, false),
                TeacherName = t.RealName,
                ReviewedTime = f.UpdatedTime ?? f.CreatedTime
            })
            .ToListAsync();

        foreach (var row in rows.Where(x => x.Id > 0))
        {
            row.IsOffline = IsOfflineContent(row.Content);
            var files = await _submissionFileRepo.AsQueryable()
                .InnerJoin<FileResource>((sf, fr) => sf.FileId == fr.Id)
                .Where((sf, fr) => sf.SubmissionId == row.Id)
                .Select((sf, fr) => new
                {
                    Id = fr.Id,
                    FileName = fr.FileName,
                    FileUrl = fr.FileUrl,
                    FileKey = fr.FileKey,
                    MimeType = fr.MimeType,
                    Size = fr.Size
                })
                .ToListAsync();

            row.Files = new List<SubmissionFileDto>(files.Count);
            foreach (var f in files)
            {
                row.Files.Add(new SubmissionFileDto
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

        return rows;
    }

    [Route("/api/homeworks/submissions/{submissionId:long}/review")]
    [HttpPost]
    [OperationLog("Homework", "Review")]
    public async Task<bool> ReviewSubmissionAsync(long submissionId, [FromBody] ReviewInput input)
    {
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            throw BusinessException.Forbidden("仅老师或管理员可批改作业");
        }

        var submission = await _submissionRepo.AsQueryable()
            .Where(x => x.Id == submissionId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("提交记录不存在");

        var homeworkStudent = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.Id == submission.HomeworkStudentId && x.TenantId == CurrentUser.TenantId)
            .FirstAsync() ?? throw BusinessException.NotFound("作业记录不存在");

        var homework = await GetOwnedAsync(homeworkStudent.HomeworkId, requireManager: true);
        var teacherId = isAdmin ? (CurrentUser.GetTeacherId() ?? homework.TeacherId) : CurrentUser.RequireTeacherId();

        await ApplyReviewCoreAsync(homework, homeworkStudent, submission, isNewSubmission: false, teacherId, input);
        return true;
    }

    [Route("/api/homeworks/{id:long}/students/{studentId:long}/review")]
    [HttpPost]
    [OperationLog("Homework", "Review")]
    public async Task<long> ReviewStudentAsync(long id, long studentId, [FromBody] ReviewInput input)
    {
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            throw BusinessException.Forbidden("仅老师或管理员可批改作业");
        }

        var homework = await GetOwnedAsync(id, requireManager: true);
        var teacherId = isAdmin ? (CurrentUser.GetTeacherId() ?? homework.TeacherId) : CurrentUser.RequireTeacherId();

        var homeworkStudent = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.HomeworkId == id && x.StudentId == studentId &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("该学员不在本份作业名单中");

        var submission = await _submissionRepo.AsQueryable()
            .Where(x => x.HomeworkStudentId == homeworkStudent.Id &&
                        x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .OrderByDescending(x => x.SubmitTime)
            .OrderByDescending(x => x.Id)
            .FirstAsync();

        var isNewSubmission = submission is null;
        if (submission is null)
        {
            if (!input.OfflineSubmitted)
            {
                throw BusinessException.Param("该学员尚未提交作业，请先勾选「线下提交」");
            }

            submission = new Submission
            {
                HomeworkStudentId = homeworkStudent.Id,
                SubmitTime = DateTime.UtcNow,
                Content = OfflineSubmitMarker,
                Status = (int)SubmissionStatus.Reviewed,
                Score = input.Score,
                IsLate = false
            };
            CurrentUser.FillCreate(submission, CurrentUser.TenantId, CurrentUser.UserId);
        }

        return await ApplyReviewCoreAsync(homework, homeworkStudent, submission, isNewSubmission, teacherId, input);
    }

    private async Task<long> ApplyReviewCoreAsync(
        Homework homework,
        HomeworkStudent homeworkStudent,
        Submission submission,
        bool isNewSubmission,
        long teacherId,
        ReviewInput input)
    {
        if (input.Score.HasValue)
        {
            if (!homework.ScoreEnabled)
            {
                throw BusinessException.Param("该作业未开启评分");
            }

            if (input.Score.Value < 0)
            {
                throw BusinessException.Param("评分不能小于 0");
            }

            if (homework.MaxScore.HasValue && input.Score.Value > homework.MaxScore.Value)
            {
                throw BusinessException.Param($"评分不能大于最高分 {homework.MaxScore}");
            }
        }

        submission.Score = input.Score;
        submission.Status = (int)SubmissionStatus.Reviewed;
        if (!isNewSubmission)
        {
            CurrentUser.FillUpdate(submission, CurrentUser.UserId);
        }

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            if (isNewSubmission)
            {
                submission.Id = await _submissionRepo.Insertable(submission).ExecuteReturnBigIdentityAsync();
            }
            else
            {
                await _submissionRepo.Updateable(submission)
                    .UpdateColumns(x => new { x.Score, x.Status, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }

            var feedback = await _homeworkFeedbackRepo.AsQueryable()
                .Where(x => x.SubmissionId == submission.Id && x.TenantId == CurrentUser.TenantId)
                .FirstAsync();

            var isNewFeedback = feedback is null;
            if (feedback is null)
            {
                feedback = new HomeworkFeedback
                {
                    SubmissionId = submission.Id,
                    TeacherId = teacherId,
                    ReviewStatus = (int)ReviewStatus.Reviewed
                };
                CurrentUser.FillCreate(feedback, CurrentUser.TenantId, CurrentUser.UserId);
            }
            else
            {
                CurrentUser.FillUpdate(feedback, CurrentUser.UserId);
            }

            feedback.Score = input.Score;
            feedback.Comment = input.Comment;
            feedback.HasFlower = input.HasFlower;
            if (!string.IsNullOrWhiteSpace(input.SignatureData))
            {
                feedback.SignatureData = input.SignatureData;
            }

            if (isNewFeedback)
            {
                await _homeworkFeedbackRepo.Insertable(feedback).ExecuteCommandAsync();
            }
            else
            {
                await _homeworkFeedbackRepo.Updateable(feedback)
                    .UpdateColumns(x => new
                    {
                        x.Score, x.Comment, x.SignatureData, x.HasFlower, x.UpdatedTime, x.UpdatedUserId
                    })
                    .ExecuteCommandAsync();
            }

            await _homeworkStudentRepo.Updateable()
                .SetColumns(x => x.Status == (int)HomeworkStudentStatus.Reviewed)
                .Where(x => x.Id == homeworkStudent.Id)
                .ExecuteCommandAsync();
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        await _messageWriter.SendToStudentAsync(
            CurrentUser.TenantId,
            homeworkStudent.StudentId,
            MessageType.Homework,
            "作业已批改",
            $"《{homework.Title}》已被批改，请查看反馈",
            RelatedType.Homework,
            homework.Id);

        // 家长端通知：老师评分后，家长同样要收到（与学生同一条口径）
        await _messageWriter.SendToParentsOfStudentsAsync(
            CurrentUser.TenantId,
            [homeworkStudent.StudentId],
            MessageType.Homework,
            "孩子作业已批改",
            $"《{homework.Title}》已被老师批改{(input.Score.HasValue ? (homework.MaxScore is > 5 ? $"，得分 {input.Score} 分" : $"，评价 {input.Score} 星") : "")}",
            RelatedType.Homework,
            homework.Id);

        // 教师端通知
        var teacherUserId = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == homework.TeacherId && x.TenantId == CurrentUser.TenantId)
            .Select(x => x.UserId)
            .FirstAsync();
        if (teacherUserId > 0)
        {
            await _messageWriter.SendAsync(
                CurrentUser.TenantId,
                teacherUserId,
                MessageType.Homework,
                "作业已批改",
                $"已完成《{homework.Title}》的作业批改{(input.Score.HasValue ? (homework.MaxScore is > 5 ? $"，得分 {input.Score} 分" : $"，评价 {input.Score} 星") : "")}",
                RelatedType.Homework,
                homework.Id);
        }

        // 微信订阅消息：作业批改（学生 + 家长 + 老师）
        var stuInfo = await _studentRepo.AsQueryable()
            .Where(x => x.Id == homeworkStudent.StudentId && x.TenantId == CurrentUser.TenantId)
            .Select(x => new { x.UserId, x.RealName })
            .FirstAsync();
        var reviewParentIds = await _parentLookup.GetParentUserIdsAsync(homeworkStudent.StudentId);
        var reviewWxUsers = new List<long>(reviewParentIds);
        if (stuInfo?.UserId is > 0) reviewWxUsers.Add(stuInfo.UserId.Value);
        if (teacherUserId > 0) reviewWxUsers.Add(teacherUserId);

        var reviewWxData = new Dictionary<string, object>
        {
            ["thing1"] = WeChatTemplateValue.Thing(homework.Title, "作业批改"),
            ["thing6"] = WeChatTemplateValue.Thing(stuInfo?.RealName, "学员"),
            ["number4"] = WeChatTemplateValue.Number(input.Score),
            ["thing7"] = WeChatTemplateValue.Thing(input.Comment, "已完成批改，点击查看详情")
        };
        await _messageWriter.SendWeChatSubscribeAsync(
            CurrentUser.TenantId,
            reviewWxUsers,
            AppConstants.TemplateCode.HomeworkReviewed,
            reviewWxData,
            page: $"pages/hw-detail/hw-detail?id={homework.Id}");

        return submission.Id;
    }

    private async Task ReplaceHomeworkFilesAsync(long homeworkId, List<long> fileIds)
    {
        var now = DateTime.UtcNow;
        await _homeworkFileRepo.Updateable()
            .SetColumns(x => new HomeworkFile
            {
                IsDeleted = true,
                UpdatedTime = now,
                UpdatedUserId = CurrentUser.UserId
            })
            .Where(x => x.HomeworkId == homeworkId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .ExecuteCommandAsync();

        var distinctIds = fileIds.Where(x => x > 0).Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            return;
        }

        var validIds = await _fileResourceRepo.AsQueryable()
            .Where(x => distinctIds.Contains(x.Id) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.Id)
            .ToListAsync();

        var validSet = validIds.ToHashSet();
        var rows = new List<HomeworkFile>();
        var sort = 1;
        foreach (var fid in distinctIds)
        {
            if (!validSet.Contains(fid)) continue;
            var row = new HomeworkFile
            {
                HomeworkId = homeworkId,
                FileId = fid,
                SortNo = sort++
            };
            CurrentUser.FillCreate(row, CurrentUser.TenantId, CurrentUser.UserId);
            rows.Add(row);
        }

        if (rows.Count > 0)
        {
            await _homeworkFileRepo.Insertable(rows).ExecuteCommandAsync();
        }
    }
}
