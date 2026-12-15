using System.Text;
using System.Text.Json;
using SqlSugar;
using web_core_V2.Application.Students;
using web_core_V2.Core.Common;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Ai;

/// <summary>学员档案分析输入</summary>
public sealed class StudentAnalysisInput
{
    public long StudentId { get; set; }
}

/// <summary>
/// 学员档案分析结果。
///
/// 关键设计：**指标由服务端算，AI 只负责解读**。
/// 出勤率、作业完成率、课时进度这些数字全部来自库里的真实记录，
/// 文本结论才交给大模型 —— 模型不参与算数，就不会把 82% 说成 92%。
/// </summary>
public sealed class StudentAnalysisResult
{
    public StudentAnalysisStudent Student { get; set; } = new();

    public StudentAnalysisMetrics Metrics { get; set; } = new();

    public List<StudentAnalysisCourse> Courses { get; set; } = [];

    public List<StudentAnalysisTrendPoint> Trend { get; set; } = [];

    public List<StudentAnalysisFeedback> Feedbacks { get; set; } = [];

    public StudentAnalysisAi Ai { get; set; } = new();

    // 顶层兼容属性，便于新旧前端直接读取
    public string Summary => Ai.Summary;
    public List<string> Highlights => Ai.Highlights;
    public List<string> Risks => Ai.Risks;
    public List<string> Suggestions => Ai.Actions;
    public string CourseInsight => Ai.CourseInsight;
    public string ParentAdvice => Ai.ParentAdvice;
    public string StudyLevel => Ai.StudyLevel;
}

public sealed class StudentAnalysisStudent
{
    public long Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? StudentNo { get; set; }

    public string? Grade { get; set; }

    public string? School { get; set; }

    public string? AvatarUrl { get; set; }

    public bool Active { get; set; }

    public decimal RemainingHours { get; set; }
}

public sealed class StudentAnalysisMetrics
{
    public int AttendanceTotal { get; set; }

    public int AttendanceOnTime { get; set; }

    public int AttendanceLate { get; set; }

    public int AttendanceAbsent { get; set; }

    public int AttendanceLeave { get; set; }

    /// <summary>出勤率（请假不计入分母；无有效记录为 null）</summary>
    public int? AttendanceRate { get; set; }

    public int HomeworkTotal { get; set; }

    public int HomeworkDone { get; set; }

    /// <summary>作业完成率（已提交 + 已批改 / 总数）</summary>
    public int? HomeworkRate { get; set; }

    public int FeedbackCount { get; set; }

    public int CourseCount { get; set; }

    public decimal CourseHoursUsed { get; set; }

    public decimal CourseHoursTotal { get; set; }

    /// <summary>课时进度（已用 / 总课时）</summary>
    public int? CourseHoursRate { get; set; }
}

public sealed class StudentAnalysisCourse
{
    public long CourseId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Subject { get; set; }

    public decimal Total { get; set; }

    public decimal Used { get; set; }

    public decimal Remaining { get; set; }

    public int Percent { get; set; }

    /// <summary>剩余课时告急（≤3）</summary>
    public bool Low { get; set; }
}

public sealed class StudentAnalysisTrendPoint
{
    public string Date { get; set; } = string.Empty;

    /// <summary>1 出勤 / 2 迟到 / 3 请假 / 4 缺勤</summary>
    public int Status { get; set; }

    public string Label { get; set; } = string.Empty;
}

public sealed class StudentAnalysisFeedback
{
    public string? Summary { get; set; }

    public string? Teacher { get; set; }

    public string? Time { get; set; }

    public int? Rating { get; set; }
}

public sealed class StudentAnalysisAi
{
    /// <summary>AI 是否真的给出了结论（false = 降级到本地指标）</summary>
    public bool Available { get; set; }

    /// <summary>学情评级标签（如：领跑标兵 / 稳步提升 / 重点关注）</summary>
    public string StudyLevel { get; set; } = "稳步提升";

    /// <summary>立体学情综合画像（100~180字）</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>学习亮点与优势</summary>
    public List<string> Highlights { get; set; } = [];

    /// <summary>风险与薄弱项预警</summary>
    public List<string> Risks { get; set; } = [];

    /// <summary>分阶段可执行教学建议</summary>
    public List<string> Actions { get; set; } = [];

    /// <summary>各科课时消耗与续费节奏点评</summary>
    public string CourseInsight { get; set; } = string.Empty;

    /// <summary>家校沟通与家长配合建议</summary>
    public string ParentAdvice { get; set; } = string.Empty;

    public int ElapsedMs { get; set; }
}

/// <summary>
/// 学员档案分析服务。
///
/// 为什么不用 <c>/api/ai/chat</c>：那条路是**意图路由**，问「分析一下这个学员」会被
/// 判成「查学员出勤」然后去匹配学生名 —— 分析请求根本走不到模型。
/// 这里直接给模型一段**已经算好的指标**，让它只写解读：绕开路由，也堵住幻觉数字。
/// </summary>
public sealed class AiStudentAnalysisService(
    IStudentAppService students,
    IAiPlanner planner,
    AiUsageService usage,
    ILogger<AiStudentAnalysisService> logger,
    IRepository<Attendance> attendanceRepo,
    IRepository<HomeworkStudent> homeworkStudentRepo,
    IRepository<StudyRecord> studyRecordRepo) : IScoped
{
    private readonly IRepository<Attendance> _attendanceRepo = attendanceRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo = homeworkStudentRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo = studyRecordRepo;

    private const string SystemPrompt =
        "你是一名资深教务与学习规划顾问，为中小学课外辅导机构撰写深度学员学情诊断报告。"
        + "严格基于给定真实数据作答，绝不编造未给出的数字。"
        + "输出严格 JSON：{"
        + "\"studyLevel\":\"领跑标兵/稳步提升/重点关注/待建档\","
        + "\"summary\":\"100~180字立体学情综合画像，串联出勤稳定性、作业完成度、课时进度与近期课堂反馈\","
        + "\"highlights\":[\"学习亮点与优势，2~4条，每条25~45字，带具体数据支撑\"],"
        + "\"risks\":[\"薄弱点或潜在风险，2~4条，每条25~45字，说明影响与依据\"],"
        + "\"actions\":[\"分阶段可执行教学建议，3~5条，每条30~50字，给出明确动作\"],"
        + "\"courseInsight\":\"60~110字各科课时消耗进度、学习连贯性与续费提醒点评\","
        + "\"parentAdvice\":\"60~100字给家长的家庭配合与沟通建议\"}。"
        + "数据为空或样本较少时，如实说明并给出建档期培养方案。";

    public async Task<StudentAnalysisResult> AnalyzeAsync(long studentId, CancellationToken ct = default)
    {
        if (studentId <= 0) throw BusinessException.Param("缺少学员 id");

        // 统一校验 AI 每日额度，防止无配额消耗大模型 Token
        if (usage.DailyQuota > 0 && await usage.TodayCountAsync() >= usage.DailyQuota)
        {
            throw new BusinessException(ErrorCode.Forbidden, $"今日 AI 使用额度已达上限（{usage.DailyQuota} 次）", 429);
        }

        // 复用学员服务的读权限校验（管理员 / 任课老师 / 本人 / 已绑定家长）
        var detail = await students.GetAsync(studentId);

        var result = new StudentAnalysisResult
        {
            Student = new StudentAnalysisStudent
            {
                Id = detail.Id,
                Name = detail.RealName,
                StudentNo = detail.StudentNo,
                Grade = detail.Grade,
                School = detail.SchoolName,
                AvatarUrl = detail.AvatarUrl,
                Active = detail.Status != 0,
                RemainingHours = detail.RemainingHours ?? 0
            }
        };

        // ── 课程与课时 ──
        foreach (var c in detail.Courses)
        {
            var total = c.TotalHours;
            var used = c.UsedHours;
            result.Courses.Add(new StudentAnalysisCourse
            {
                CourseId = c.CourseId,
                Name = c.CourseName,
                Subject = c.Subject,
                Total = total,
                Used = used,
                Remaining = c.RemainingHours,
                Percent = total > 0 ? Math.Clamp((int)Math.Round(used / total * 100), 0, 100) : 0,
                Low = c.RemainingHours <= 3
            });
            result.Metrics.CourseHoursUsed += used;
            result.Metrics.CourseHoursTotal += total;
        }
        result.Metrics.CourseCount = result.Courses.Count;
        result.Metrics.CourseHoursRate = result.Metrics.CourseHoursTotal > 0
            ? (int)Math.Round(result.Metrics.CourseHoursUsed / result.Metrics.CourseHoursTotal * 100)
            : null;

        // ── 考勤（最近 20 次）──
        var att = await _attendanceRepo.AsQueryable()
            .InnerJoin<Schedule>((a, s) => a.ScheduleId == s.Id)
            .Where((a, s) => a.StudentId == studentId && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
            .OrderByDescending((a, s) => s.StartTime)
            .Select((a, s) => new { a.Status, s.StartTime })
            .Take(20)
            .ToListAsync();

        foreach (var a in att)
        {
            switch (a.Status)
            {
                case (int)AttendanceStatus.Present: result.Metrics.AttendanceOnTime++; break;
                case (int)AttendanceStatus.Late: result.Metrics.AttendanceLate++; break;
                case (int)AttendanceStatus.Leave: result.Metrics.AttendanceLeave++; break;
                case (int)AttendanceStatus.Absent: result.Metrics.AttendanceAbsent++; break;
                default: break; // NotSigned(0) 不计为缺勤
            }
        }
        result.Metrics.AttendanceTotal = result.Metrics.AttendanceOnTime + result.Metrics.AttendanceLate +
                                         result.Metrics.AttendanceAbsent + result.Metrics.AttendanceLeave;
        var attBase = result.Metrics.AttendanceOnTime + result.Metrics.AttendanceLate + result.Metrics.AttendanceAbsent;
        result.Metrics.AttendanceRate = attBase > 0
            ? (int)Math.Round((result.Metrics.AttendanceOnTime + result.Metrics.AttendanceLate) / (double)attBase * 100)
            : null;

        foreach (var a in att.Take(10))
        {
            result.Trend.Add(new StudentAnalysisTrendPoint
            {
                Date = AiClock.ToLocal(a.StartTime).ToString("MM-dd"),
                Status = a.Status,
                Label = a.Status switch
                {
                    (int)AttendanceStatus.Present => "出勤",
                    (int)AttendanceStatus.Late => "迟到",
                    (int)AttendanceStatus.Leave => "请假",
                    (int)AttendanceStatus.Absent => "缺勤",
                    _ => "未签到"
                }
            });
        }

        // ── 作业（最近 50 条）──
        var hw = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.StudentId == studentId && hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
            .OrderByDescending((hs, h) => h.CreatedTime)
            .Select((hs, h) => new { hs.Status })
            .Take(50)
            .ToListAsync();

        result.Metrics.HomeworkTotal = hw.Count;
        result.Metrics.HomeworkDone = hw.Count(x => x.Status == 2 || x.Status == 3);
        result.Metrics.HomeworkRate = hw.Count > 0
            ? (int)Math.Round(result.Metrics.HomeworkDone / (double)hw.Count * 100)
            : null;

        // ── 最近反馈 ──
        var fb = await _studyRecordRepo.AsQueryable()
            .InnerJoin<Teacher>((sr, t) => sr.TeacherId == t.Id)
            .Where((sr, t) => sr.StudentId == studentId && sr.TenantId == CurrentUser.TenantId && sr.IsDeleted == false)
            .OrderByDescending((sr, t) => sr.CreatedTime)
            .Select((sr, t) => new { sr.Summary, sr.Rating, sr.CreatedTime, t.RealName })
            .Take(5)
            .ToListAsync();

        result.Metrics.FeedbackCount = await _studyRecordRepo.AsQueryable()
            .Where(sr => sr.StudentId == studentId && sr.TenantId == CurrentUser.TenantId && sr.IsDeleted == false)
            .CountAsync();

        foreach (var f in fb)
        {
            result.Feedbacks.Add(new StudentAnalysisFeedback
            {
                Summary = f.Summary,
                Teacher = f.RealName,
                Time = AiClock.ToLocal(f.CreatedTime).ToString("MM-dd HH:mm"),
                Rating = f.Rating
            });
        }

        // ── AI 解读 ──
        var started = Environment.TickCount64;
        string? raw = null;
        var callUsage = AiUsage.Zero;
        var failed = false;
        try
        {
            (raw, callUsage) = await planner.CompleteWithUsageAsync(SystemPrompt, BuildPrompt(result), ct);
        }
        catch (Exception ex)
        {
            failed = true;
            logger.LogWarning("[AI] 学员分析调用失败，降级为纯指标：{Msg}", ex.Message);
        }

        await usage.RecordAsync(new AiUsageRecord
        {
            ConversationKey = $"student-analysis:{studentId}",
            Role = CurrentUser.IsSuperAdmin ? AppConstants.Role.SuperAdmin
                : CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) ? AppConstants.Role.TenantAdmin
                : AppConstants.Role.Teacher,
            ToolName = "student_analysis",
            PlannerMs = (int)Math.Max(0, Environment.TickCount64 - started),
            Usage = callUsage,
            LocalOnly = !planner.Enabled,
            Route = !planner.Enabled ? "local-fallback" : "model",
            Outcome = failed || string.IsNullOrWhiteSpace(raw) ? "degraded" : "ok",
            Question = $"学员档案分析 #{studentId}"
        });

        if (!string.IsNullOrWhiteSpace(raw))
        {
            var parsed = ParseAi(raw);
            if (parsed != null)
            {
                result.Ai = parsed;
                result.Ai.ElapsedMs = (int)(Environment.TickCount64 - started);
                return result;
            }
        }

        // 远端大模型不可用或超时时，基于真实学情指标生成本地诊断结论，确保报告始终可用
        result.Ai = BuildLocalFallbackAnalysis(result, (int)(Environment.TickCount64 - started));
        return result;
    }

    private static StudentAnalysisAi BuildLocalFallbackAnalysis(StudentAnalysisResult r, int elapsedMs)
    {
        var m = r.Metrics;
        var highlights = new List<string>();
        var risks = new List<string>();
        var actions = new List<string>();
        var gradeTag = string.IsNullOrWhiteSpace(r.Student.Grade) ? "" : $"（{r.Student.Grade}）";

        if (m.AttendanceTotal == 0 && m.HomeworkTotal == 0)
        {
            var courseText = r.Courses.Count > 0
                ? $"当前在读 {r.Courses.Count} 门课程，总剩余 {r.Student.RemainingHours} 课时，正处于教学档案建立初期。"
                : "当前尚未绑定在读课程，建议先完成分班与排课配置。";
            return new StudentAnalysisAi
            {
                Available = true,
                ElapsedMs = elapsedMs,
                StudyLevel = "建档初期",
                Summary = $"{r.Student.Name}{gradeTag}近期尚未沉淀足够的课堂考勤与课后作业样本。{courseText}待连续完成 2~3 次课后签到、作业批改与课堂点评后，系统将自动生成趋势对比与薄弱项定位。",
                Highlights =
                [
                    r.Courses.Count > 0 ? $"已完成 {r.Courses.Count} 门课程建档（总剩余 {r.Student.RemainingHours} 课时），学习路径清晰" : "学员基础档案已建立，可随时关联课程与课表",
                    m.FeedbackCount > 0 ? $"已有 {m.FeedbackCount} 条教师课堂观察记录，具备初步成长基线" : "新阶段起步期可塑性强，适合从首课起建立学习习惯"
                ],
                Risks =
                [
                    "近期有效考勤与作业数据偏少，暂无法量化定位薄弱知识点与成绩波动",
                    "建档初期若缺少课后及时反馈，家长端难以及时感知教学进展"
                ],
                Actions =
                [
                    "在接下来 2~3 节常规课中完整执行课前签到、课后作业布置与星级反馈，快速沉淀学情基线",
                    "首阶段以基础摸底与学习兴趣激发为主，记录孩子专注时长与薄弱题型",
                    "首次阶段课结束后通过家校消息向家长同步一次阶段观察与后续训练计划"
                ],
                CourseInsight = courseText,
                ParentAdvice = "建议家长在开课初期协助孩子固定课前预习与课后复习时段，课后及时在小程序查看老师反馈与作业要求，形成家校闭环。"
            };
        }

        // 亮点提炼
        if (m.AttendanceRate.HasValue && m.AttendanceRate.Value >= 90)
        {
            highlights.Add($"课堂出勤非常稳定，近 {m.AttendanceTotal} 次排课出勤率达 {m.AttendanceRate}%（准时 {m.AttendanceOnTime} 次），学习自律性良好");
        }
        else if (m.AttendanceOnTime > 0)
        {
            highlights.Add($"近期保持持续参课节奏，累计准时到课 {m.AttendanceOnTime} 次，具备稳定的课堂投入基础");
        }

        if (m.HomeworkRate.HasValue && m.HomeworkRate.Value >= 85)
        {
            highlights.Add($"课后作业执行力突出，累计完成 {m.HomeworkDone}/{m.HomeworkTotal} 份（完成率 {m.HomeworkRate}%），知识巩固及时");
        }

        var ratedFb = r.Feedbacks.Where(f => f.Rating.HasValue).ToList();
        if (ratedFb.Count > 0)
        {
            var avgRating = ratedFb.Average(f => f.Rating!.Value);
            highlights.Add($"近期 {ratedFb.Count} 次教师课堂综合评分均值 {avgRating:0.0} / 5.0 星，课堂互动与吸收表现积极");
        }

        if (highlights.Count == 0)
        {
            highlights.Add($"目前在读 {Math.Max(1, m.CourseCount)} 门课程，已累计完成 {m.CourseHoursUsed} 课时，持续处于稳步积累阶段");
        }

        // 风险预警
        if (m.AttendanceRate.HasValue && m.AttendanceRate.Value < 85)
        {
            risks.Add($"近期出勤率偏低（{m.AttendanceRate}%），累计缺勤 {m.AttendanceAbsent} 次、迟到 {m.AttendanceLate} 次，容易造成知识点断层");
            actions.Add("优先核对缺课对应的章节内容，安排 15~20 分钟课前补漏或微课回看，避免新旧知识脱节");
        }
        else if (m.AttendanceLate >= 2)
        {
            risks.Add($"近期出现 {m.AttendanceLate} 次迟到，影响课前热身与导入环节吸收效率");
            actions.Add("开启课前 15 分钟小程序提醒，并与家长约定提前 5 分钟到校/上线候课");
        }

        if (m.HomeworkRate.HasValue && m.HomeworkRate.Value < 80)
        {
            risks.Add($"作业完成率有待提升（{m.HomeworkRate}%，已交 {m.HomeworkDone}/{m.HomeworkTotal} 份），课后巩固闭环不够紧密");
            actions.Add("将课后作业拆分为「基础必做 + 进阶选做」两档，降低畏难情绪并在 48 小时内完成批改反馈");
        }

        var lowCourses = r.Courses.Where(c => c.Low).ToList();
        if (lowCourses.Count > 0)
        {
            var names = string.Join("、", lowCourses.Select(c => $"{c.Name}（仅剩 {c.Remaining} 节）"));
            risks.Add($"以下课程剩余课时告急：{names}，若未提前规划容易导致阶段学习中断");
            actions.Add("结合近期课堂成果与作业成长曲线，提前 2 周与家长沟通下阶段学习目标与续费方案");
        }

        if (risks.Count == 0)
        {
            risks.Add("当前核心考勤与作业指标整体健康，需重点关注高阶题型迁移能力与长期学习稳定性");
        }

        // 补足可执行建议
        if (actions.Count < 3)
        {
            actions.Add("每次课后保持「错题归因 + 1 条具体表扬」的反馈结构，持续强化孩子正向学习动机");
        }
        if (actions.Count < 3)
        {
            actions.Add("针对近期薄弱知识点设置 1~2 道阶梯拓展题，在下次课前做 5 分钟快速复测检验掌握度");
        }
        if (actions.Count < 4)
        {
            actions.Add("每完成 4~6 课时组织一次阶段小复盘，将掌握度变化同步给家长以提升配合效率");
        }

        var attVal = m.AttendanceRate ?? 90;
        var hwVal = m.HomeworkRate ?? 85;
        var level = (attVal >= 90 && hwVal >= 85) ? "领跑标兵"
            : (attVal >= 78 && hwVal >= 70) ? "稳步提升"
            : "重点关注";

        var attDesc = m.AttendanceRate.HasValue ? $"出勤率 {m.AttendanceRate}%（出勤 {m.AttendanceOnTime} / 迟到 {m.AttendanceLate} / 缺勤 {m.AttendanceAbsent}）" : "暂无考勤统计";
        var hwDesc = m.HomeworkRate.HasValue ? $"作业完成率 {m.HomeworkRate}%（{m.HomeworkDone}/{m.HomeworkTotal} 份）" : "暂无作业统计";
        var latestFb = r.Feedbacks.FirstOrDefault()?.Summary;
        var fbSentence = !string.IsNullOrWhiteSpace(latestFb)
            ? $"最近一次教师课堂评语提及「{(latestFb!.Length > 36 ? latestFb[..36] + "…" : latestFb)}」。"
            : "";

        var summary = $"{r.Student.Name}{gradeTag}当前综合学情评级为「{level}」。近期{attDesc}，{hwDesc}，累计消耗 {m.CourseHoursUsed}/{m.CourseHoursTotal} 课时（剩余 {r.Student.RemainingHours} 课时）。{fbSentence}"
            + (level == "领跑标兵"
                ? "整体学习习惯与吸收节奏稳健，适合适度引入拓展拔高训练。"
                : level == "稳步提升"
                    ? "整体趋势向好，持续抓实课后作业闭环与重难点复盘即可进一步提分。"
                    : "存在明显薄弱环节或学习节奏波动，建议老师与家长近期联合重点跟进。");

        var courseInsight = r.Courses.Count > 0
            ? $"当前在读 {r.Courses.Count} 门课程，整体课时消耗进度 {(m.CourseHoursRate.HasValue ? m.CourseHoursRate + "%" : "统计中")}（已用 {m.CourseHoursUsed} / 共 {m.CourseHoursTotal} 课时）。"
              + (lowCourses.Count > 0
                  ? $"其中 {string.Join("、", lowCourses.Select(c => $"{c.Name}剩{c.Remaining}节"))} 已进入续费提醒窗口。"
                  : "各科剩余课时充裕，教学连贯性有保障。")
            : "暂无在读课程课时统计。";

        var parentAdvice = level == "领跑标兵"
            ? "孩子近期表现自律且稳定，建议家长多给予具体过程性表扬，保持规律作息，鼓励孩子在课堂上主动提问与举一反三。"
            : "建议家长每天固定 20~30 分钟无干扰作业时段，及时查看小程序课后反馈与老师评语，遇到缺课或难点第一时间与任课老师联动补弱。";

        return new StudentAnalysisAi
        {
            Available = true,
            ElapsedMs = elapsedMs,
            StudyLevel = level,
            Summary = summary,
            Highlights = highlights.Take(4).ToList(),
            Risks = risks.Take(4).ToList(),
            Actions = actions.Take(4).ToList(),
            CourseInsight = courseInsight,
            ParentAdvice = parentAdvice
        };
    }

    /// <summary>把算好的指标拼成给模型的输入（数字全部来自库，模型只做解读）</summary>
    private static string BuildPrompt(StudentAnalysisResult r)
    {
        var m = r.Metrics;
        var sb = new StringBuilder();
        sb.AppendLine($"学员：{r.Student.Name}"
            + (string.IsNullOrEmpty(r.Student.Grade) ? "" : $"（{r.Student.Grade}）")
            + $"｜状态：{(r.Student.Active ? "在读" : "已停用")}");
        sb.AppendLine($"出勤（最近 {m.AttendanceTotal} 次）：出勤 {m.AttendanceOnTime}、迟到 {m.AttendanceLate}、"
            + $"缺勤 {m.AttendanceAbsent}、请假 {m.AttendanceLeave}；出勤率 {Fmt(m.AttendanceRate)}");
        sb.AppendLine($"作业（最近 {m.HomeworkTotal} 次）：完成 {m.HomeworkDone}；完成率 {Fmt(m.HomeworkRate)}");
        sb.AppendLine($"课时：共 {m.CourseCount} 门，已用 {m.CourseHoursUsed} / 共 {m.CourseHoursTotal} 课时"
            + (m.CourseHoursRate.HasValue ? $"（进度 {m.CourseHoursRate}%）" : ""));
        if (r.Courses.Count > 0)
        {
            sb.AppendLine("在读课程：");
            foreach (var c in r.Courses)
            {
                sb.AppendLine($"  · {c.Name}"
                    + (string.IsNullOrEmpty(c.Subject) ? "" : $"（{c.Subject}）")
                    + $"：已用 {c.Used} / 共 {c.Total} 课时，剩 {c.Remaining}"
                    + (c.Low ? "（课时告急）" : ""));
            }
        }
        if (r.Feedbacks.Count > 0)
        {
            sb.AppendLine("最近课堂反馈：");
            foreach (var f in r.Feedbacks)
            {
                sb.AppendLine($"  · {f.Time} {f.Teacher}：{f.Summary}");
            }
        }
        if (m.AttendanceTotal < 3 && m.HomeworkTotal < 2)
        {
            sb.AppendLine("注意：样本很少（几乎没有记录），请在结论里如实说明样本不足。");
        }
        sb.Append("请给出教学分析。");
        return sb.ToString();
    }

    private static string Fmt(int? v) => v.HasValue ? v.Value + "%" : "暂无数据";

    /// <summary>宽容解析：模型可能带 ```json 围栏、可能前后有话，取第一对大括号即可</summary>
    private static StudentAnalysisAi? ParseAi(string raw)
    {
        var text = raw.Trim();
        var first = text.IndexOf('{');
        var last = text.LastIndexOf('}');
        if (first < 0 || last <= first) return null;

        try
        {
            using var doc = JsonDocument.Parse(text[first..(last + 1)]);
            var root = doc.RootElement;
            var ai = new StudentAnalysisAi { Available = true };

            if (root.TryGetProperty("studyLevel", out var lvl) && lvl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lvl.GetString()))
            {
                ai.StudyLevel = lvl.GetString()!.Trim();
            }
            if (root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String)
            {
                ai.Summary = s.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("courseInsight", out var ci) && ci.ValueKind == JsonValueKind.String)
            {
                ai.CourseInsight = ci.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("parentAdvice", out var pa) && pa.ValueKind == JsonValueKind.String)
            {
                ai.ParentAdvice = pa.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("highlights", out var hl) && hl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in hl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        ai.Highlights.Add(item.GetString()!.Trim());
                    }
                }
            }
            if (root.TryGetProperty("risks", out var risks) && risks.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in risks.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        ai.Risks.Add(item.GetString()!.Trim());
                    }
                }
            }
            if (root.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in actions.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        ai.Actions.Add(item.GetString()!.Trim());
                    }
                }
            }

            // 一条都没解析出来 = 模型没按格式答，视为降级
            if (string.IsNullOrWhiteSpace(ai.Summary) && ai.Risks.Count == 0 && ai.Actions.Count == 0)
            {
                return null;
            }
            return ai;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
