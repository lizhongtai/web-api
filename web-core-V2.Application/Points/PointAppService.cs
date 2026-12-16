using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Points.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Redis;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Points;

/// <summary>
/// 积分管理服务：
/// - 课后反馈打分自动记分：5星+1 / 4星+0.5 / 3星0 / 2星-0.5 / 1星-1
/// - 自动幂等回填历史课后反馈记录到积分明细，确保已有反馈全部可见
/// - 老师/管理员手动加减分（备注必填）
/// - 兑换礼物固定扣减 30 分（需学生手写签名确认）
/// </summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class PointAppService : IPointAppService, IDynamicApiController, IScoped
{
    public const decimal RedeemCost = 30m;
    public const int SourceFeedback = 1;
    public const int SourceManualAdd = 2;
    public const int SourceManualDeduct = 3;
    public const int SourceRedeem = 4;

    private readonly IRepository<StudentPointRecord> _pointRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<SysUser> _userRepo;
    private readonly IRepository<CourseStudent> _courseStudentRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<Course> _courseRepo;
    private readonly IRepository<Teacher> _teacherRepo;
    private readonly IDistributedLockService _lock;
    private readonly IMessageWriter _messageWriter;
    private readonly IDataScopeService _dataScope;

    public PointAppService(
        IRepository<StudentPointRecord> pointRepo,
        IRepository<StudyRecord> studyRecordRepo,
        IRepository<Student> studentRepo,
        IRepository<SysUser> userRepo,
        IRepository<CourseStudent> courseStudentRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<Course> courseRepo,
        IRepository<Teacher> teacherRepo,
        IDistributedLockService distributedLock,
        IMessageWriter messageWriter,
        IDataScopeService dataScope)
    {
        _pointRepo = pointRepo;
        _studyRecordRepo = studyRecordRepo;
        _studentRepo = studentRepo;
        _userRepo = userRepo;
        _courseStudentRepo = courseStudentRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _scheduleRepo = scheduleRepo;
        _courseRepo = courseRepo;
        _teacherRepo = teacherRepo;
        _lock = distributedLock;
        _messageWriter = messageWriter;
        _dataScope = dataScope;
    }

    public static decimal MapRatingToPoints(int rating) => rating switch
    {
        >= 5 => 1.0m,
        4 => 0.5m,
        3 => 0m,
        2 => -0.5m,
        _ => -1.0m
    };

    public static string SourceTypeLabel(int sourceType) => sourceType switch
    {
        SourceFeedback => "课后反馈打分",
        SourceManualAdd => "手动加分",
        SourceManualDeduct => "手动减分",
        SourceRedeem => "兑换礼物",
        _ => "积分变动"
    };

    /// <summary>
    /// 幂等补齐历史课后反馈记录对应的积分流水（部署前已写过的课后反馈也会自动出现在总分与明细中）
    /// </summary>
    private async Task SyncHistoricalFeedbackPointsAsync(List<long> studentIds)
    {
        if (studentIds.Count == 0)
        {
            return;
        }

        // 并发读接口触发历史反馈同步时加租户级/学生级锁，防止同一 StudyRecord 重复入账积分
        var lockKey = studentIds.Count == 1
            ? $"point:sync:{CurrentUser.TenantId}:{studentIds[0]}"
            : $"point:sync:{CurrentUser.TenantId}:batch";
        await using var syncLock = await _lock.LockAsync(lockKey, TimeSpan.FromSeconds(10));
        if (!syncLock.Acquired)
        {
            return;
        }

        var studyRecords = await _studyRecordRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && studentIds.Contains(x.StudentId))
            .OrderBy(x => x.CreatedTime)
            .ToListAsync();

        if (studyRecords.Count == 0)
        {
            return;
        }

        var studyIds = studyRecords.Select(x => x.Id).ToList();
        var syncedIds = (await _pointRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId &&
                        x.IsDeleted == false &&
                        x.SourceType == SourceFeedback &&
                        x.RelatedId != null &&
                        studyIds.Contains(x.RelatedId.Value))
            .Select(x => x.RelatedId!.Value)
            .ToListAsync())
            .ToHashSet();

        var missing = studyRecords.Where(sr => !syncedIds.Contains(sr.Id)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var toInsert = missing.Select(sr => new StudentPointRecord
        {
            TenantId = sr.TenantId,
            StudentId = sr.StudentId,
            SourceType = SourceFeedback,
            Points = MapRatingToPoints(sr.Rating),
            RelatedId = sr.Id,
            ScheduleId = sr.ScheduleId,
            Remark = $"课后反馈 {sr.Rating} 星评分",
            OperatorId = sr.CreatedUserId ?? 0,
            CreatedTime = sr.CreatedTime,
            CreatedUserId = sr.CreatedUserId
        }).ToList();

        await _pointRepo.InsertRangeAsync(toInsert);
    }

    /// <summary>学生积分总览列表（支持搜索 & 仅看可兑换）</summary>
    [Route("/api/points/students")]
    [HttpGet]
    public async Task<PointOverviewDto> GetStudentsOverviewAsync(
        [FromQuery] string? keyword = null,
        [FromQuery] bool onlyRedeemable = false)
    {
        CurrentUser.RequireAdminOrTeacher();

        var students = await QueryAccessibleStudentsAsync(keyword);
        if (students.Count == 0)
        {
            return new PointOverviewDto { RedeemThreshold = RedeemCost };
        }

        var studentIds = students.Select(x => x.Id).ToList();
        await SyncHistoricalFeedbackPointsAsync(studentIds);

        var userIds = students.Where(x => x.UserId.HasValue).Select(x => x.UserId!.Value).Distinct().ToList();
        var avatarMap = userIds.Count > 0
            ? (await _userRepo.AsQueryable()
                .Where(x => userIds.Contains(x.Id))
                .Select(x => new { x.Id, x.AvatarUrl })
                .ToListAsync())
                .ToDictionary(x => x.Id, x => x.AvatarUrl)
            : new Dictionary<long, string?>();

        var allRecords = await _pointRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && studentIds.Contains(x.StudentId))
            .OrderByDescending(x => x.CreatedTime)
            .OrderByDescending(x => x.Id)
            .ToListAsync();

        var recordMap = allRecords.GroupBy(x => x.StudentId).ToDictionary(g => g.Key, g => g.ToList());

        var summaries = students.Select(stu =>
        {
            recordMap.TryGetValue(stu.Id, out var list);
            list ??= [];

            var total = Math.Round(list.Sum(r => r.Points), 1);
            var feedbackPts = Math.Round(list.Where(r => r.SourceType == SourceFeedback).Sum(r => r.Points), 1);
            var manualPts = Math.Round(list.Where(r => r.SourceType is SourceManualAdd or SourceManualDeduct).Sum(r => r.Points), 1);
            var redeemedPts = Math.Round(list.Where(r => r.SourceType == SourceRedeem).Sum(r => r.Points), 1);
            var redeemedCount = list.Count(r => r.SourceType == SourceRedeem);
            var latest = list.FirstOrDefault();

            var progress = total <= 0
                ? 0
                : (int)Math.Min(100, Math.Round(total / RedeemCost * 100m, MidpointRounding.AwayFromZero));

            return new StudentPointSummaryDto
            {
                StudentId = stu.Id,
                StudentNo = stu.StudentNo,
                RealName = stu.RealName,
                Gender = stu.Gender,
                AvatarUrl = stu.UserId.HasValue && avatarMap.TryGetValue(stu.UserId.Value, out var av) ? av : null,
                TotalPoints = total,
                FeedbackPoints = feedbackPts,
                ManualPoints = manualPts,
                RedeemedPoints = redeemedPts,
                RedeemedCount = redeemedCount,
                CanRedeem = total >= RedeemCost,
                ProgressPercent = progress,
                LastChangeTime = latest?.CreatedTime,
                LastRemark = latest?.Remark
            };
        }).ToList();

        return new PointOverviewDto
        {
            TotalStudents = summaries.Count,
            RedeemableCount = summaries.Count(x => x.CanRedeem),
            TotalPoints = Math.Round(summaries.Sum(x => x.TotalPoints), 1),
            TotalRedeemedCount = summaries.Sum(x => x.RedeemedCount),
            RedeemThreshold = RedeemCost,
            Items = (onlyRedeemable ? summaries.Where(x => x.CanRedeem) : summaries)
                .OrderByDescending(x => x.TotalPoints)
                .ThenBy(x => x.RealName, StringComparer.Ordinal)
                .ToList()
        };
    }

    /// <summary>全部学生的积分流水明细（包含课后反馈、手动加减分、兑换礼物）</summary>
    [Route("/api/points/records")]
    [HttpGet]
    public async Task<PagedPointRecordsDto> GetAllRecordsAsync(
        [FromQuery] long? studentId = null,
        [FromQuery] int? sourceType = null,
        [FromQuery] string? keyword = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        CurrentUser.RequireAdminOrTeacher();

        var students = await QueryAccessibleStudentsAsync(null);
        if (studentId.HasValue && studentId.Value > 0)
        {
            students = students.Where(x => x.Id == studentId.Value).ToList();
        }
        if (students.Count == 0)
        {
            return new PagedPointRecordsDto();
        }

        var studentIds = students.Select(x => x.Id).ToList();
        await SyncHistoricalFeedbackPointsAsync(studentIds);

        var studentMap = students.ToDictionary(x => x.Id);

        var ascRecords = await _pointRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && studentIds.Contains(x.StudentId))
            .OrderBy(x => x.CreatedTime)
            .OrderBy(x => x.Id)
            .ToListAsync();

        var operatorIds = ascRecords.Select(x => x.OperatorId).Where(x => x > 0).Distinct().ToList();
        var operatorMap = operatorIds.Count > 0
            ? (await _userRepo.AsQueryable()
                .Where(x => operatorIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Nickname })
                .ToListAsync())
                .ToDictionary(x => x.Id, x => x.Nickname)
            : new Dictionary<long, string>();

        var lessonCtx = await LoadLessonContextAsync(ascRecords);

        var runningMap = new Dictionary<long, decimal>();
        var enriched = new List<StudentPointRecordDto>(ascRecords.Count);
        foreach (var rec in ascRecords)
        {
            runningMap.TryGetValue(rec.StudentId, out var cur);
            cur = Math.Round(cur + rec.Points, 1);
            runningMap[rec.StudentId] = cur;

            studentMap.TryGetValue(rec.StudentId, out var stu);
            lessonCtx.TryGetValue(rec.Id, out var linfo);
            enriched.Add(new StudentPointRecordDto
            {
                Id = rec.Id,
                StudentId = rec.StudentId,
                StudentName = stu?.RealName ?? "学员",
                StudentNo = stu?.StudentNo ?? "",
                StudentGender = stu?.Gender,
                SourceType = rec.SourceType,
                SourceTypeName = SourceTypeLabel(rec.SourceType),
                Points = Math.Round(rec.Points, 1),
                BalanceAfter = cur,
                Remark = rec.Remark,
                SignatureUrl = rec.SignatureUrl,
                OperatorName = operatorMap.TryGetValue(rec.OperatorId, out var opName) ? opName : "系统",
                ScheduleId = linfo?.ScheduleId ?? rec.ScheduleId,
                CourseName = linfo?.CourseName,
                Subject = linfo?.Subject,
                ScheduleNo = linfo?.ScheduleNo,
                LessonStartTime = linfo?.LessonStartTime,
                LessonEndTime = linfo?.LessonEndTime,
                TeacherName = linfo?.TeacherName,
                Rating = linfo?.Rating,
                CreatedTime = rec.CreatedTime
            });
        }

        enriched.Reverse();

        IEnumerable<StudentPointRecordDto> filtered = enriched;
        if (sourceType.HasValue && sourceType.Value > 0)
        {
            // sourceType=23 表示「全部手动调分（加分+减分）」
            filtered = sourceType.Value == 23
                ? filtered.Where(x => x.SourceType is SourceManualAdd or SourceManualDeduct)
                : filtered.Where(x => x.SourceType == sourceType.Value);
        }
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim();
            filtered = filtered.Where(x =>
                x.StudentName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                x.StudentNo.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(x.CourseName) && x.CourseName.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(x.TeacherName) && x.TeacherName.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(x.Remark) && x.Remark.Contains(kw, StringComparison.OrdinalIgnoreCase)));
        }

        var list = filtered.ToList();
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        return new PagedPointRecordsDto
        {
            Total = list.Count,
            Items = list.Skip((page - 1) * pageSize).Take(pageSize).ToList()
        };
    }

    /// <summary>单个学生的积分流水明细（含每笔变动后的结余与兑换签名图）</summary>
    [Route("/api/points/students/{studentId:long}/records")]
    [HttpGet]
    public async Task<StudentPointLedgerDto> GetStudentRecordsAsync(
        long studentId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        var student = await EnsureStudentReadableAsync(studentId);
        await SyncHistoricalFeedbackPointsAsync([studentId]);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var ascRecords = await _pointRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.StudentId == studentId && x.IsDeleted == false)
            .OrderBy(x => x.CreatedTime)
            .OrderBy(x => x.Id)
            .ToListAsync();

        var operatorIds = ascRecords.Select(x => x.OperatorId).Where(x => x > 0).Distinct().ToList();
        var operatorMap = operatorIds.Count > 0
            ? (await _userRepo.AsQueryable()
                .Where(x => operatorIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Nickname })
                .ToListAsync())
                .ToDictionary(x => x.Id, x => x.Nickname)
            : new Dictionary<long, string>();

        var lessonCtx = await LoadLessonContextAsync(ascRecords);

        decimal running = 0m;
        var enriched = new List<StudentPointRecordDto>(ascRecords.Count);
        foreach (var rec in ascRecords)
        {
            running = Math.Round(running + rec.Points, 1);
            lessonCtx.TryGetValue(rec.Id, out var linfo);
            enriched.Add(new StudentPointRecordDto
            {
                Id = rec.Id,
                StudentId = rec.StudentId,
                StudentName = student.RealName,
                StudentNo = student.StudentNo,
                StudentGender = student.Gender,
                SourceType = rec.SourceType,
                SourceTypeName = SourceTypeLabel(rec.SourceType),
                Points = Math.Round(rec.Points, 1),
                BalanceAfter = running,
                Remark = rec.Remark,
                SignatureUrl = rec.SignatureUrl,
                OperatorName = operatorMap.TryGetValue(rec.OperatorId, out var opName) ? opName : "系统",
                ScheduleId = linfo?.ScheduleId ?? rec.ScheduleId,
                CourseName = linfo?.CourseName,
                Subject = linfo?.Subject,
                ScheduleNo = linfo?.ScheduleNo,
                LessonStartTime = linfo?.LessonStartTime,
                LessonEndTime = linfo?.LessonEndTime,
                TeacherName = linfo?.TeacherName,
                Rating = linfo?.Rating,
                CreatedTime = rec.CreatedTime
            });
        }

        enriched.Reverse();

        return new StudentPointLedgerDto
        {
            StudentId = student.Id,
            StudentNo = student.StudentNo,
            RealName = student.RealName,
            Gender = student.Gender,
            TotalPoints = running,
            CanRedeem = running >= RedeemCost,
            RedeemThreshold = RedeemCost,
            RedeemedCount = ascRecords.Count(x => x.SourceType == SourceRedeem),
            Total = enriched.Count,
            Items = enriched.Skip((page - 1) * pageSize).Take(pageSize).ToList()
        };
    }

    /// <summary>手动加分 / 减分（备注必填）</summary>
    [Route("/api/points/adjust")]
    [HttpPost]
    [OperationLog("Point", "Adjust")]
    public async Task<PointMutationResultDto> AdjustAsync([FromBody] AdjustPointInput input)
    {
        CurrentUser.RequireAdminOrTeacher();

        var student = await EnsureStudentAccessibleAsync(input.StudentId);

        await using var locker = await _lock.LockAsync(
            $"point:student:{CurrentUser.TenantId}:{student.Id}",
            TimeSpan.FromSeconds(10));
        if (!locker.Acquired)
        {
            throw BusinessException.StatusInvalid("该学员积分正在变动中，请稍候重试");
        }

        await SyncHistoricalFeedbackPointsAsync([student.Id]);

        var points = Math.Round(input.Points, 1);
        if (points == 0m)
        {
            throw BusinessException.Param("积分变动值不能为 0");
        }
        if (Math.Abs(points) > 5m)
        {
            throw BusinessException.Param("单次加减分不能超过 ±5 分");
        }
        if ((Math.Abs(points) * 10m) % 5m != 0m)
        {
            throw BusinessException.Param("单次加减分步长须为 0.5 分");
        }

        var remark = input.Remark?.Trim();
        if (string.IsNullOrWhiteSpace(remark))
        {
            throw BusinessException.Param("请输入加减分备注");
        }

        var record = new StudentPointRecord
        {
            StudentId = student.Id,
            SourceType = points > 0 ? SourceManualAdd : SourceManualDeduct,
            Points = points,
            Remark = remark,
            OperatorId = CurrentUser.UserId
        };
        CurrentUser.FillCreate(record, CurrentUser.TenantId, CurrentUser.UserId);
        record.Id = await _pointRepo.Insertable(record).ExecuteReturnBigIdentityAsync();

        var total = await GetStudentTotalPointsAsync(student.Id);
        var signText = points > 0 ? $"+{points:0.#}" : $"{points:0.#}";
        var title = points > 0 ? $"{student.RealName} 获得积分奖励" : $"{student.RealName} 积分变动通知";
        var content = $"老师{(points > 0 ? "加分" : "扣分")} {signText} 分（备注：{remark}），当前总积分：{total:0.#} 分";

        await _messageWriter.SendToStudentAsync(CurrentUser.TenantId, student.Id, MessageType.Study, title, content, RelatedType.None, record.Id);
        await _messageWriter.SendToParentsOfStudentsAsync(CurrentUser.TenantId, [student.Id], MessageType.Study, title, content, RelatedType.None, record.Id);

        return new PointMutationResultDto
        {
            RecordId = record.Id,
            TotalPoints = total,
            CanRedeem = total >= RedeemCost
        };
    }

    /// <summary>兑换礼物（固定扣减 30 分，需学生手写签名确认）</summary>
    [Route("/api/points/redeem")]
    [HttpPost]
    [OperationLog("Point", "Redeem")]
    public async Task<PointMutationResultDto> RedeemGiftAsync([FromBody] RedeemGiftInput input)
    {
        CurrentUser.RequireAdminOrTeacher();

        var student = await EnsureStudentAccessibleAsync(input.StudentId);

        var signature = input.SignatureUrl?.Trim();
        if (string.IsNullOrWhiteSpace(signature))
        {
            throw BusinessException.Param("兑换礼物必须由学生手写签名确认");
        }

        await using var locker = await _lock.LockAsync(
            $"point:student:{CurrentUser.TenantId}:{student.Id}",
            TimeSpan.FromSeconds(10));
        if (!locker.Acquired)
        {
            throw BusinessException.StatusInvalid("积分兑换处理中，请稍候重试");
        }

        await SyncHistoricalFeedbackPointsAsync([student.Id]);

        var currentTotal = await GetStudentTotalPointsAsync(student.Id);
        if (currentTotal < RedeemCost)
        {
            throw BusinessException.Param($"当前积分为 {currentTotal:0.#} 分，不足 {RedeemCost:0.#} 分，暂不可兑换礼物");
        }

        var giftName = string.IsNullOrWhiteSpace(input.GiftName) ? "课堂礼物" : input.GiftName.Trim();
        var remarkText = string.IsNullOrWhiteSpace(input.Remark)
            ? $"兑换礼物：{giftName}"
            : $"兑换礼物：{giftName}（{input.Remark.Trim()}）";

        var record = new StudentPointRecord
        {
            StudentId = student.Id,
            SourceType = SourceRedeem,
            Points = -RedeemCost,
            Remark = remarkText,
            SignatureUrl = signature,
            OperatorId = CurrentUser.UserId
        };
        CurrentUser.FillCreate(record, CurrentUser.TenantId, CurrentUser.UserId);
        record.Id = await _pointRepo.Insertable(record).ExecuteReturnBigIdentityAsync();

        var newTotal = Math.Round(currentTotal - RedeemCost, 1);
        var title = $"{student.RealName} 兑换礼物成功";
        var content = $"已消耗 {RedeemCost:0.#} 积分{remarkText}（学生已签名确认），当前剩余积分：{newTotal:0.#} 分";

        await _messageWriter.SendToStudentAsync(CurrentUser.TenantId, student.Id, MessageType.Study, title, content, RelatedType.None, record.Id);
        await _messageWriter.SendToParentsOfStudentsAsync(CurrentUser.TenantId, [student.Id], MessageType.Study, title, content, RelatedType.None, record.Id);

        return new PointMutationResultDto
        {
            RecordId = record.Id,
            TotalPoints = newTotal,
            CanRedeem = newTotal >= RedeemCost
        };
    }

    private async Task<List<Student>> QueryAccessibleStudentsAsync(string? keyword)
    {
        var studentQuery = _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        if (!CurrentUser.IsAdmin && CurrentUser.GetTeacherId() is { } teacherId)
        {
            var coCourseIds = await _studentRepo.AsSugarClient().Queryable<CourseTeacher>()
                .Where(ct => ct.TenantId == CurrentUser.TenantId && ct.TeacherId == teacherId && ct.IsDeleted == false)
                .Select(ct => ct.CourseId)
                .Distinct()
                .ToListAsync();

            studentQuery = studentQuery.Where(x =>
                x.CreatedUserId == CurrentUser.UserId
                || SqlFunc.Subqueryable<CourseStudent>()
                    .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
                    .Where((cs, c) => cs.StudentId == x.Id && cs.IsDeleted == false && c.IsDeleted == false &&
                        (c.TeacherId == teacherId || coCourseIds.Contains(c.Id)))
                    .Any()
                || SqlFunc.Subqueryable<ScheduleStudent>()
                    .InnerJoin<Schedule>((ss, sc) => ss.ScheduleId == sc.Id)
                    .Where((ss, sc) => ss.StudentId == x.Id && sc.TeacherId == teacherId && ss.IsDeleted == false && sc.IsDeleted == false)
                    .Any());
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim();
            studentQuery = studentQuery.Where(x => x.RealName.Contains(kw) || x.StudentNo.Contains(kw));
        }

        return await studentQuery.OrderBy(x => x.RealName).ToListAsync();
    }

    private async Task<decimal> GetStudentTotalPointsAsync(long studentId)
    {
        var list = await _pointRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.StudentId == studentId && x.IsDeleted == false)
            .Select(x => x.Points)
            .ToListAsync();
        return Math.Round(list.Sum(), 1);
    }

    /// <summary>校验读取单个学员积分明细的权限：管理员 / 任课或自建老师 / 学生本人 / 已绑定家长均可查看</summary>
    private async Task<Student> EnsureStudentReadableAsync(long studentId)
    {
        var student = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("学生不存在");

        if (CurrentUser.IsAdmin || student.CreatedUserId == CurrentUser.UserId)
        {
            return student;
        }

        if ((CurrentUser.StudentId.HasValue && CurrentUser.StudentId.Value == studentId) ||
            (student.UserId.HasValue && student.UserId.Value == CurrentUser.UserId))
        {
            return student;
        }

        if (await _dataScope.CanAccessStudentAsync(studentId))
        {
            return student;
        }

        throw BusinessException.Forbidden("无权查看该学员的积分明细");
    }

    private async Task<Student> EnsureStudentAccessibleAsync(long studentId)
    {
        var student = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("学生不存在");

        if (CurrentUser.IsAdmin || student.CreatedUserId == CurrentUser.UserId)
        {
            return student;
        }

        var teacherId = CurrentUser.RequireTeacherId();
        var inCourse = await _courseStudentRepo.AsQueryable()
            .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
            .Where((cs, c) => cs.StudentId == studentId && cs.IsDeleted == false && c.IsDeleted == false &&
                (c.TeacherId == teacherId ||
                 SqlFunc.Subqueryable<CourseTeacher>()
                     .Where(ct => ct.CourseId == c.Id && ct.TeacherId == teacherId && ct.IsDeleted == false)
                     .Any()))
            .AnyAsync();

        if (!inCourse)
        {
            var inSchedule = await _scheduleStudentRepo.AsQueryable()
                .InnerJoin<Schedule>((ss, sc) => ss.ScheduleId == sc.Id)
                .Where((ss, sc) => ss.StudentId == studentId && sc.TeacherId == teacherId && ss.IsDeleted == false && sc.IsDeleted == false)
                .AnyAsync();

            if (!inSchedule)
            {
                throw BusinessException.Forbidden("无权操作非名下学生的积分");
            }
        }

        return student;
    }

    private sealed class LessonContextInfo
    {
        public long? ScheduleId { get; set; }
        public string? CourseName { get; set; }
        public string? Subject { get; set; }
        public string? ScheduleNo { get; set; }
        public DateTime? LessonStartTime { get; set; }
        public DateTime? LessonEndTime { get; set; }
        public string? TeacherName { get; set; }
        public int? Rating { get; set; }
    }

    private async Task<Dictionary<long, LessonContextInfo>> LoadLessonContextAsync(List<StudentPointRecord> records)
    {
        var result = new Dictionary<long, LessonContextInfo>();
        if (records.Count == 0) return result;

        var feedbackRelatedIds = records
            .Where(x => x.SourceType == SourceFeedback && x.RelatedId.HasValue && x.RelatedId.Value > 0)
            .Select(x => x.RelatedId!.Value)
            .Distinct()
            .ToList();

        var studyMap = feedbackRelatedIds.Count > 0
            ? (await _studyRecordRepo.AsQueryable()
                .Where(x => feedbackRelatedIds.Contains(x.Id))
                .Select(x => new { x.Id, x.ScheduleId, x.Rating })
                .ToListAsync())
                .ToDictionary(x => x.Id, x => (x.ScheduleId, x.Rating))
            : new Dictionary<long, (long? ScheduleId, int Rating)>();

        var scheduleIds = new HashSet<long>();
        foreach (var rec in records)
        {
            if (rec.ScheduleId.HasValue && rec.ScheduleId.Value > 0)
            {
                scheduleIds.Add(rec.ScheduleId.Value);
            }
            else if (rec.SourceType == SourceFeedback &&
                     rec.RelatedId.HasValue &&
                     studyMap.TryGetValue(rec.RelatedId.Value, out var sr) &&
                     sr.ScheduleId.HasValue &&
                     sr.ScheduleId.Value > 0)
            {
                scheduleIds.Add(sr.ScheduleId.Value);
            }
        }

        var scheduleMap = scheduleIds.Count > 0
            ? (await _scheduleRepo.AsQueryable()
                .Where(x => scheduleIds.Contains(x.Id))
                .Select(x => new { x.Id, x.CourseId, x.TeacherId, x.ScheduleNo, x.StartTime, x.EndTime })
                .ToListAsync())
                .ToDictionary(x => x.Id, x => (x.Id, x.CourseId, x.TeacherId, x.ScheduleNo, x.StartTime, x.EndTime))
            : new Dictionary<long, (long Id, long CourseId, long TeacherId, string ScheduleNo, DateTime StartTime, DateTime EndTime)>();

        var courseIds = scheduleMap.Values.Select(x => x.CourseId).Where(x => x > 0).Distinct().ToList();
        var courseMap = courseIds.Count > 0
            ? (await _courseRepo.AsQueryable()
                .Where(x => courseIds.Contains(x.Id))
                .Select(x => new { x.Id, x.CourseName, x.Subject })
                .ToListAsync())
                .ToDictionary(x => x.Id, x => (x.CourseName, x.Subject))
            : new Dictionary<long, (string CourseName, string? Subject)>();

        var teacherIds = scheduleMap.Values.Select(x => x.TeacherId).Where(x => x > 0).Distinct().ToList();
        var teacherMap = teacherIds.Count > 0
            ? (await _teacherRepo.AsQueryable()
                .Where(x => teacherIds.Contains(x.Id))
                .Select(x => new { x.Id, x.RealName })
                .ToListAsync())
                .ToDictionary(x => x.Id, x => x.RealName)
            : new Dictionary<long, string>();

        foreach (var rec in records)
        {
            long? sid = rec.ScheduleId;
            int? rating = null;
            if (rec.SourceType == SourceFeedback &&
                rec.RelatedId.HasValue &&
                studyMap.TryGetValue(rec.RelatedId.Value, out var sr))
            {
                rating = sr.Rating;
                if (!sid.HasValue || sid.Value <= 0) sid = sr.ScheduleId;
            }

            if (sid.HasValue && scheduleMap.TryGetValue(sid.Value, out var sch))
            {
                var hasCourse = courseMap.TryGetValue(sch.CourseId, out var crs);
                teacherMap.TryGetValue(sch.TeacherId, out var tName);
                result[rec.Id] = new LessonContextInfo
                {
                    ScheduleId = sch.Id,
                    CourseName = hasCourse ? crs.CourseName : null,
                    Subject = hasCourse ? crs.Subject : null,
                    ScheduleNo = sch.ScheduleNo,
                    LessonStartTime = sch.StartTime,
                    LessonEndTime = sch.EndTime,
                    TeacherName = tName,
                    Rating = rating
                };
            }
            else if (rating.HasValue)
            {
                result[rec.Id] = new LessonContextInfo
                {
                    ScheduleId = sid,
                    Rating = rating
                };
            }
        }

        return result;
    }
}
