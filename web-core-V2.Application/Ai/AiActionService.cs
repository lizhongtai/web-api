using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using SqlSugar;
using web_core_V2.Core.Common;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Application.Ai;

/// <summary>
/// 写动作执行链。**全部动作共用这一条链**，五个步骤缺一不可：
///
///   ① <b>解析</b>：把「明天下午三点那节」resolve 成唯一 ID。解析不唯一或有歧义 → **不猜**，反问。
///   ② <b>校验</b>：按 Guards 查状态机（以源码为准），不满足就直接说原因，不出确认卡。
///   ③ <b>出卡</b>：把理解到的参数**原样回显**，一个字段都不省。这一屏是用户唯一的纠错机会。
///   ④ <b>消费</b>：确认键是一次性幂等键，5 分钟过期。防连点两次 / 卡片放着半小时后被点 / 同一条被重放。
///   ⑤ <b>执行</b>：以当前用户身份**转发原请求**到既有端点 —— 不是直接调 Application service，
///      因为 <c>[OperationLog]</c> 挂在 Controller action 上，绕过 Controller 就等于绕过审计。
///
/// ═══ 为什么是转发而不是直调 ═══
/// 直调 service 会静默跳过三样东西：权限校验、操作日志、以及各端点自己的状态机闸门。
/// 转发一次多花 2-5ms，换来的是「AI 做的事和别人做的事走同一条路」——
/// 这是可审计的前提，没有它，审计表里就永远看不出哪些数据是 AI 改的。
///
/// ═══ 已知边界（如实标注）═══
///   · 票据存进程内，多实例部署不共享（横向扩容前要换成 Redis 或表）；
///   · 转发走 loopback，需要服务能访问自己（Ai:SelfBaseUrl 可覆盖）。
/// </summary>
public sealed class AiActionService(
    AiTicketStore tickets,
    IHttpClientFactory httpFactory,
    IHttpContextAccessor http,
    IConfiguration config,
    AiUsageService usage,
    ILogger<AiActionService> logger,
    IRepository<Course> courseRepo,
    IRepository<Homework> homeworkRepo,
    IRepository<HomeworkStudent> homeworkStudentRepo,
    IRepository<LeaveRequest> leaveRequestRepo,
    IRepository<Parent> parentRepo,
    IRepository<ParentConfirmation> parentConfirmationRepo,
    IRepository<ParentStudent> parentStudentRepo,
    IRepository<Schedule> scheduleRepo,
    IRepository<ScheduleStudent> scheduleStudentRepo,
    IRepository<Student> studentRepo,
    IRepository<StudyRecord> studyRecordRepo,
    IRepository<Submission> submissionRepo)
{
    private readonly IRepository<Course> _courseRepo = courseRepo;
    private readonly IRepository<Homework> _homeworkRepo = homeworkRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo = homeworkStudentRepo;
    private readonly IRepository<LeaveRequest> _leaveRequestRepo = leaveRequestRepo;
    private readonly IRepository<Parent> _parentRepo = parentRepo;
    private readonly IRepository<ParentConfirmation> _parentConfirmationRepo = parentConfirmationRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo = parentStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo = scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo = scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo = studentRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo = studyRecordRepo;
    private readonly IRepository<Submission> _submissionRepo = submissionRepo;

    private long TenantId => CurrentUser.TenantId;

    private string Role => CurrentUser.Roles.FirstOrDefault() ?? string.Empty;

    /* ═══════════════════════ ① 解析 + ② 校验 + ③ 出卡 ═══════════════════════ */

    /// <summary>
    /// 尝试把「动作 + 参数」准备成一张确认卡。
    ///
    /// <para><c>Kind</c>：ok 出卡 / missing 参数不全 / ambiguous 对象不唯一 / blocked 被闸门拦下 / disabled 已关闭。</para>
    ///
    /// 除 ok 之外一律**不执行也不硬猜**：调用方按 Kind 分别处理 ——
    /// missing 退成跳转待办、ambiguous 去反问候选、blocked 说清规则。
    /// </summary>
    public async Task<AiPrepareResult> PrepareAsync(
        AiTodoDefinition def,
        Dictionary<string, string> rawArgs,
        string conversationKey)
    {
        if (!def.Executable)
        {
            return AiPrepareResult.Of("disabled", null);
        }

        if (!AllowExecute)
        {
            return AiPrepareResult.Of("disabled", "系统当前关闭了「对话内执行」，只能生成待办");
        }

        var args = AiActionArgs.Normalize(rawArgs);

        // 「AI 没听懂」的排查入口：模型到底往哪个键里填了什么。
        // 只有这一处能区分「模型没填」和「填了但解析器读错键」——
        // 之前「取消这周三的课」告成「这两天没找到课次」就是后者，光看回复永远查不出来。
        logger.LogInformation("[AI-ARGS] {Code} => {Args}", def.Code,
            string.Join(" | ", args.Select(kv => kv.Key + "=" + kv.Value)));

        // 闸门里要读原始参数（notice 的标题/正文、结论词），先挂上再校验
        _lastArgs = args;

        // 必填项在解析前先卡一道：少参数时给的是「还差什么」，不是「没找到」
        var missing = RequiredMissing(def, args);
        if (missing.Count > 0)
        {
            return AiPrepareResult.Of("missing", $"还差{string.Join("、", missing)}");
        }

        var resolved = await ResolveAsync(def, args);
        if (!resolved.Ok)
        {
            var kind = resolved.Candidates.Count > 0 ? "ambiguous" : "missing";
            return AiPrepareResult.Of(kind, resolved.Problem, resolved.Candidates);
        }

        if (await GuardAsync(def, resolved) is { } blocked)
        {
            return AiPrepareResult.Of("blocked", blocked, ids: resolved.Ids);
        }

        // ④ 出卡前就把票发好：卡上带的就是这张票，点下去才消费。
        // 票里存的是**已经渲染完的请求体**，执行时不再二次解析参数 ——
        // 否则「点确认」和「看确认」可能不是同一件事。
        var path = RenderPath(def.Path!, resolved.Ids);
        var body = RenderBody(def.Body, resolved, args);

        if (body.BlockReason is not null)
        {
            return AiPrepareResult.Of("missing", body.BlockReason);
        }

        var ticket = tickets.Put(
            CurrentUser.UserId,
            TenantId,
            conversationKey,
            def.Code,
            def.Title,
            def.Method!,
            path,
            body.Json,
            def.Receipt,
            def.Impact,
            resolved.Facts);

        return AiPrepareResult.Of("ok", null, [], new AiPreparedAction
        {
            Code = def.Code,
            Title = def.Title,
            Method = def.Method!,
            Path = path,
            Body = body.Json,
            Receipt = def.Receipt,
            Impact = def.Impact,
            Facts = resolved.Facts,
            Ticket = ticket.Ticket,
            ExpiresAt = ticket.ExpiresAt
        });
    }

    /// <summary>开关：出问题时可一键退回「只跳转」，不用改代码</summary>
    private bool AllowExecute => config.GetValue("Ai:AllowExecute", true);

    private static List<string> RequiredMissing(AiTodoDefinition def, Dictionary<string, string> args)
    {
        var missing = new List<string>();
        foreach (var field in def.RequiredFields)
        {
            var key = AiActionArgs.Canonical(field);

            // 结论类字段允许由解析器按语义补（「批了」→ approved=true），这里只做粗筛
            if (key is "conclusion" or "remark" or "comment" or "remark")
            {
                continue;
            }

            if (!args.ContainsKey(key) || string.IsNullOrWhiteSpace(args[key]))
            {
                // 课次类动作允许「不给课次但给时间」，交给解析器判断，避免误报缺参
                if (key == "schedule" && args.ContainsKey("time"))
                {
                    continue;
                }

                missing.Add(field);
            }
        }

        return missing;
    }

    /* ───────────────── 解析器（按「实体」注册，不按动作注册） ───────────────── */

    /// <summary>
    /// 解析器字典。键是**实体**（schedule / leaveRequest / submission / …），不是动作编码 ——
    /// 所以 30 个动作共用 11 个解析器，加动作不用加解析器。
    /// </summary>
    private async Task<AiResolveOutcome> ResolveAsync(AiTodoDefinition def, Dictionary<string, string> args)
        => (def.Resolve ?? "none") switch
        {
            "none" => AiResolveOutcome.Success([], []),
            "schedule" => await ResolveScheduleAsync(args),
            "schedule+time" => await ResolveScheduleWithTimeAsync(args),
            "course+students+time" => await ResolveCourseStudentsTimeAsync(args),
            "course+deadline" => await ResolveCourseDeadlineAsync(args),
            "leaveRequest" => await ResolveLeaveRequestAsync(args),
            "submission" => await ResolveSubmissionAsync(args),
            "homework" => await ResolveHomeworkAsync(args),
            "confirmation" => await ResolveConfirmationAsync(args),
            "subscriptions" => ResolveSubscriptions(args),
            "audience" => ResolveAudience(args),
            _ => AiResolveOutcome.Fail("这个动作还没配解析器")
        };

    /// <summary>
    /// 只跳转（L2）的动作不出确认票，但待办卡仍要知道「是哪一条」才谈得上直达：这里借道解析器只取 id。
    /// 取不到就返回空 —— 宁可不定位，也不能定位错。
    /// </summary>
    public async Task<Dictionary<string, long>> TryResolveIdsAsync(AiTodoDefinition def, Dictionary<string, string> args)
    {
        if (string.IsNullOrWhiteSpace(def.Resolve) || def.Resolve == "none")
        {
            return [];
        }

        try
        {
            var resolved = await ResolveAsync(def, AiActionArgs.Normalize(args));
            return resolved.Ok ? resolved.Ids : [];
        }
        catch (Exception ex)
        {
            // 定位取不到只影响「能不能直达」，不该让整张待办卡消失
            logger.LogInformation(ex, "[AI] 待办卡定位解析失败：{Code}", def.Code);
            return [];
        }
    }

    /// <summary>课次解析：时间窗 → 学生过滤 → 唯一性判定</summary>
    private async Task<AiResolveOutcome> ResolveScheduleAsync(Dictionary<string, string> args)
    {
        var found = await FindSchedulesAsync(args);
        if (found.Problem is not null)
        {
            return AiResolveOutcome.Fail(found.Problem, found.Candidates);
        }

        var hit = found.Items[0];
        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["schedule"] = hit.Id },
            hit.Facts());
    }

    private async Task<AiResolveOutcome> ResolveScheduleWithTimeAsync(Dictionary<string, string> args)
    {
        var found = await FindSchedulesAsync(args);
        if (found.Problem is not null)
        {
            return AiResolveOutcome.Fail(found.Problem, found.Candidates);
        }

        var hit = found.Items[0];
        var target = AiTimeExpr.Parse(AiActionArgs.Get(args, "time"));
        if (target is null)
        {
            // 不猜时间：宁可让用户去页面选，也不要挪到一个「听起来像」的时刻
            return AiResolveOutcome.Fail("没有识别出要挪到哪一天几点，说个具体时间（比如「明天下午三点」）");
        }

        var start = target.Value;

        // 时长沿用原课次，不另问 —— 这是「调课」，不是「重排一节课」
        var duration = hit.EndTime - hit.StartTime;
        if (duration <= TimeSpan.Zero)
        {
            duration = TimeSpan.FromMinutes(60);
        }

        var facts = hit.Facts();
        facts["新时段"] = AiTimeExpr.Human(start) + "–" + start.Add(duration).ToString("HH:mm");

        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["schedule"] = hit.Id },
            facts,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // 钟面时间原样交给转发目标：IScheduleAppService 的 Reschedule/Makeup 都按「naive = 本地」调 ToUtc()，
                // 这里先转一次 UTC 会被再减一次时区差，课就挪到早 8 小时去了。
                ["newStart"] = start.ToString("yyyy-MM-ddTHH:mm:ss"),
                ["newEnd"] = start.Add(duration).ToString("yyyy-MM-ddTHH:mm:ss"),
                ["schedule"] = hit.Id.ToString(),
                ["student"] = hit.StudentIds.FirstOrDefault().ToString()
            });
    }

    private async Task<AiResolveOutcome> ResolveCourseStudentsTimeAsync(Dictionary<string, string> args)
    {
        var timeText = AiActionArgs.Get(args, "time");
        var target = AiTimeExpr.Parse(timeText);
        if (target is null)
        {
            return AiResolveOutcome.Fail("没识别出上课时间，说个具体时间（比如「明天下午三点」）");
        }

        var start = target.Value;

        var course = await FindCourseAsync(AiActionArgs.Get(args, "course"));
        if (course.Problem is not null)
        {
            return AiResolveOutcome.Fail(course.Problem, course.Candidates);
        }

        var students = await FindStudentsAsync(AiActionArgs.Get(args, "student") ?? AiActionArgs.Get(args, "students"));
        if (students.Problem is not null)
        {
            return AiResolveOutcome.Fail(students.Problem, students.Candidates);
        }

        var duration = TimeSpan.FromMinutes(course.Item.DurationMinutes > 0 ? course.Item.DurationMinutes : 60);
        var picked = students.Item!;
        var location = AiActionArgs.Get(args, "location") ?? string.Empty;

        var facts = new Dictionary<string, string>
        {
            ["课程"] = course.Item.CourseName,
            ["学员"] = string.Join("、", picked.Select(x => x.RealName)),
            ["新时段"] = AiTimeExpr.Human(start) + "–" + start.Add(duration).ToString("HH:mm")
        };

        if (!string.IsNullOrWhiteSpace(location))
        {
            facts["地点"] = location;
        }

        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["course"] = course.Item.Id },
            facts,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // 钟面时间原样交给 /api/schedules：它按「naive = 本地」调 ToUtc()，这里先转 UTC 会被再减一次时区差。
                ["newStart"] = start.ToString("yyyy-MM-ddTHH:mm:ss"),
                ["newEnd"] = start.Add(duration).ToString("yyyy-MM-ddTHH:mm:ss"),
                ["course"] = course.Item.Id.ToString(),
                ["students"] = JsonSerializer.Serialize(picked.Select(x => x.Id).ToArray()),
                // 地点在网页排课表单里写着「可空」，这里也得允许空着：不填进值表就会被判成缺参数，
                // 于是说全了课程/学员/时间也仍然出不了确认卡，只能跳去排课页。
                ["location"] = location
            });
    }

    private async Task<AiResolveOutcome> ResolveCourseDeadlineAsync(Dictionary<string, string> args)
    {
        var course = await FindCourseAsync(AiActionArgs.Get(args, "course"));
        if (course.Problem is not null)
        {
            return AiResolveOutcome.Fail(course.Problem, course.Candidates);
        }

        var deadlineText = AiActionArgs.Get(args, "deadline", "time");
        var deadline = AiTimeExpr.ParseDay(deadlineText);
        var deadlineUtc = deadline is null
            ? (DateTime?)null
            : AiClock.ToUtc(deadline.Value.AddHours(23).AddMinutes(59));

        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["course"] = course.Item.Id },
            new Dictionary<string, string>
            {
                ["课程"] = course.Item.CourseName,
                ["标题"] = AiActionArgs.Get(args, "title") ?? "（未填标题）",
                ["截止"] = deadline is null ? "未指定" : deadline.Value.ToString("M月d日") + " 23:59"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["course"] = course.Item.Id.ToString(),
                ["deadline"] = deadlineUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ") ?? string.Empty
            });
    }

    private async Task<AiResolveOutcome> ResolveLeaveRequestAsync(Dictionary<string, string> args)
    {
        var conclusion = ReadConclusion(args);
        if (conclusion is null)
        {
            return AiResolveOutcome.Fail("要我同意还是驳回？说清楚结论我再执行");
        }

        var query = _leaveRequestRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.IsDeleted == false && x.Status == (int)LeaveRequestStatus.Pending);

        if (CurrentUser.TeacherId is { } teacherId)
        {
            var scheduleIds = await _scheduleRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.TeacherId == teacherId && x.IsDeleted == false)
                .Select(x => x.Id)
                .ToListAsync();

            query = query.Where(x => scheduleIds.Contains(x.ScheduleId));
        }

        var items = await query.OrderBy(x => x.CreatedTime).Take(30).ToListAsync();
        if (items.Count == 0)
        {
            return AiResolveOutcome.Fail("现在没有待审批的请假");
        }

        var studentFilter = AiActionArgs.Get(args, "student");
        var candidates = new List<string>();
        var matched = new List<LeaveRequest>();

        foreach (var item in items)
        {
            var schedule = await _scheduleRepo.AsQueryable()
                .Where(x => x.Id == item.ScheduleId && x.TenantId == TenantId)
                .FirstAsync();

            var names = await ScheduleStudentNamesAsync(item.ScheduleId);
            if (studentFilter is not null && !names.Any(n => n.Contains(studentFilter, StringComparison.Ordinal)))
            {
                continue;
            }

            matched.Add(item);
            candidates.Add($"{string.Join("、", names)} · {Label(schedule, null)}");
        }

        if (matched.Count == 0 && studentFilter is not null)
        {
            return AiResolveOutcome.Fail($"没找到 {studentFilter} 的待审批请假");
        }

        if (matched.Count != 1)
        {
            return AiResolveOutcome.Fail("符合条件的请假不止一条，说清楚是哪个学员的哪节课", candidates.Take(5).ToList());
        }

        var one = matched[0];
        var oneSchedule = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == one.ScheduleId && x.TenantId == TenantId)
            .FirstAsync();
        var oneNames = await ScheduleStudentNamesAsync(one.ScheduleId);

        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["leaveRequest"] = one.Id },
            new Dictionary<string, string>
            {
                ["学员"] = string.Join("、", oneNames),
                ["课次"] = Label(oneSchedule, null),
                ["结论"] = conclusion.Value ? "同意" : "驳回",
                ["原因"] = one.Reason ?? "（未填原因）"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["approved"] = conclusion.Value ? "true" : "false",
                ["remark"] = AiActionArgs.Get(args, "remark") ?? string.Empty
            });
    }

    private async Task<AiResolveOutcome> ResolveSubmissionAsync(Dictionary<string, string> args)
    {
        var homeworkFilter = AiActionArgs.Get(args, "homework", "title");
        var studentFilter = AiActionArgs.Get(args, "student");
        var score = AiActionArgs.Get(args, "score");

        if (score is null || !decimal.TryParse(score, out _))
        {
            return AiResolveOutcome.Fail("批改要给出分数");
        }

        // 注意：Submission 上没有 StudentId / HomeworkId，只有 HomeworkStudentId。
        // 直接按 Submission 上的字段筛会编译不过（早期版本就是在这里踩的），
        // 必须经 HW_HOMEWORK_STUDENT 关联一次。
        var submissions = await _submissionRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.IsDeleted == false
                                               && x.Status == (int)SubmissionStatus.Submitted)
            .OrderBy(x => x.CreatedTime)
            .Take(50)
            .ToListAsync();

        var candidates = new List<string>();
        var matched = new List<(Submission Item, string Student, string Homework)>();

        foreach (var item in submissions)
        {
            var link = await _homeworkStudentRepo.AsQueryable()
                .Where(x => x.Id == item.HomeworkStudentId && x.TenantId == TenantId)
                .FirstAsync();

            if (link is null)
            {
                continue;
            }

            var student = await _studentRepo.AsQueryable()
                .Where(x => x.Id == link.StudentId && x.TenantId == TenantId)
                .FirstAsync();
            var homework = await _homeworkRepo.AsQueryable()
                .Where(x => x.Id == link.HomeworkId && x.TenantId == TenantId)
                .FirstAsync();

            if (student is null || homework is null)
            {
                continue;
            }

            if (!CurrentUser.IsSuperAdmin && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) &&
                CurrentUser.GetTeacherId().HasValue && homework.TeacherId != CurrentUser.GetTeacherId()!.Value)
            {
                continue;
            }

            if (studentFilter is not null && !student.RealName.Contains(studentFilter, StringComparison.Ordinal))
            {
                continue;
            }

            if (homeworkFilter is not null && !homework.Title.Contains(homeworkFilter, StringComparison.Ordinal))
            {
                continue;
            }

            matched.Add((item, student.RealName, homework.Title));
            candidates.Add($"{student.RealName} · 《{homework.Title}》");
        }

        if (matched.Count == 0)
        {
            return AiResolveOutcome.Fail("没找到符合条件的待批改作业");
        }

        if (matched.Count != 1)
        {
            return AiResolveOutcome.Fail("待批改的作业不止一条，说清楚是谁的哪份", candidates.Take(5).ToList());
        }

        var hit = matched[0];
        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["submission"] = hit.Item.Id },
            new Dictionary<string, string>
            {
                ["学员"] = hit.Student,
                ["作业"] = hit.Homework,
                ["分数"] = score
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["score"] = score,
                ["comment"] = AiActionArgs.Get(args, "comment") ?? string.Empty
            });
    }

    private async Task<AiResolveOutcome> ResolveHomeworkAsync(Dictionary<string, string> args)
    {
        var filter = AiActionArgs.Get(args, "homework", "title");

        var query = _homeworkRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.IsDeleted == false);

        if (CurrentUser.TeacherId is { } teacherId)
        {
            var courseIds = await _courseRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.TeacherId == teacherId && x.IsDeleted == false)
                .Select(x => x.Id)
                .ToListAsync();
            query = query.Where(x => courseIds.Contains(x.CourseId));
        }

        var items = await query.OrderBy(x => x.CreatedTime, OrderByType.Desc).Take(30).ToListAsync();

        if (filter is not null)
        {
            items = items.Where(x => x.Title.Contains(filter, StringComparison.Ordinal)).ToList();
        }

        if (items.Count == 0)
        {
            return AiResolveOutcome.Fail(filter is null ? "没找到可操作的作业" : $"没找到标题含「{filter}」的作业");
        }

        if (items.Count > 1)
        {
            var candidates = items.Take(5).Select(x => $"《{x.Title}》").ToList();
            if (filter is null)
            {
                return AiResolveOutcome.Fail("作业不止一份，说清是哪一份", candidates);
            }

            // 标题完全相等才算唯一，避免「作业一」命中「作业一（二）」这种前缀陷阱
            var exact = items.Where(x => string.Equals(x.Title, filter, StringComparison.Ordinal)).ToList();
            if (exact.Count != 1)
            {
                return AiResolveOutcome.Fail($"「{filter}」对上了多份作业，说清是哪一份", candidates);
            }

            items = exact;
        }

        var one = items[0];
        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["homework"] = one.Id },
            new Dictionary<string, string> { ["作业"] = one.Title });
    }

    private async Task<AiResolveOutcome> ResolveConfirmationAsync(Dictionary<string, string> args)
    {
        var conclusion = ReadConclusion(args);
        if (conclusion is null)
        {
            return AiResolveOutcome.Fail("要我同意还是拒绝？说清楚结论我再执行");
        }

        var studentIds = await MyChildStudentIdsAsync();
        if (studentIds.Count == 0)
        {
            return AiResolveOutcome.Fail("当前账号名下没有绑定的孩子");
        }

        var items = await _parentConfirmationRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.IsDeleted == false
                                               && x.Status == (int)ParentConfirmStatus.Pending
                                               && studentIds.Contains(x.StudentId))
            .OrderBy(x => x.CreatedTime)
            .Take(20)
            .ToListAsync();

        if (items.Count == 0)
        {
            return AiResolveOutcome.Fail("现在没有待处理的确认单");
        }

        if (items.Count > 1)
        {
            return AiResolveOutcome.Fail(
                "待处理的确认单不止一条，说清楚是哪一件",
                items.Take(5).Select(x => x.Summary).ToList());
        }

        var one = items[0];
        return AiResolveOutcome.Success(
            new Dictionary<string, long> { ["confirmation"] = one.Id },
            new Dictionary<string, string>
            {
                ["事项"] = one.Summary,
                ["结论"] = conclusion.Value ? "同意" : "拒绝"
            },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["approved"] = conclusion.Value ? "true" : "false",
                ["remark"] = AiActionArgs.Get(args, "remark") ?? string.Empty
            });
    }

    private AiResolveOutcome ResolveSubscriptions(Dictionary<string, string> args)
    {
        var keyword = AiActionArgs.Get(args, "subscriptions");

        // 订阅模板清单由消息服务提供，这里按名称模糊匹配；匹配不到就不猜
        var codes = new List<string>();
        var names = new List<string>();
        foreach (var item in SubscriptionCatalog)
        {
            if (keyword is null || item.Value.Contains(keyword, StringComparison.Ordinal)
                                || keyword.Contains(item.Value, StringComparison.Ordinal))
            {
                codes.Add(item.Key);
                names.Add(item.Value);
            }
        }

        if (codes.Count == 0)
        {
            return AiResolveOutcome.Fail(
                "没对上要订阅哪一类提醒",
                SubscriptionCatalog.Values.ToList());
        }

        return AiResolveOutcome.Success(
            [],
            new Dictionary<string, string> { ["订阅项"] = string.Join("、", names) },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["subscriptions"] = JsonSerializer.Serialize(codes)
            });
    }

    /// <summary>订阅模板（与 IMessageAppService 的模板编码保持一致；只做名称匹配，不编造编码）</summary>
    private static readonly Dictionary<string, string> SubscriptionCatalog = new()
    {
        [AppConstants.TemplateCode.ScheduleReminder] = "课前提醒",
        [AppConstants.TemplateCode.ScheduleChanged] = "课程变更",
        [AppConstants.TemplateCode.HomeworkAssigned] = "作业布置",
        [AppConstants.TemplateCode.HomeworkReviewed] = "作业批改",
        [AppConstants.TemplateCode.AttendanceResult] = "签到结果"
    };

    private AiResolveOutcome ResolveAudience(Dictionary<string, string> args)
    {
        var text = AiActionArgs.Get(args, "audience") ?? "全部";
        var roles = new List<string>();
        var names = new List<string>();
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);

        if (isAdmin && (text.Contains("老师", StringComparison.Ordinal) || text.Contains("教师", StringComparison.Ordinal)
                                                         || text.Contains("全部", StringComparison.Ordinal)
                                                         || text.Contains("所有人", StringComparison.Ordinal)))
        {
            roles.Add(AppConstants.Role.Teacher);
            names.Add("老师");
        }

        if (text.Contains("学生", StringComparison.Ordinal) || text.Contains("全部", StringComparison.Ordinal)
                                                           || text.Contains("所有人", StringComparison.Ordinal))
        {
            roles.Add(AppConstants.Role.Student);
            names.Add("学生");
        }

        if (text.Contains("家长", StringComparison.Ordinal) || text.Contains("父母", StringComparison.Ordinal)
                                                           || text.Contains("全部", StringComparison.Ordinal)
                                                           || text.Contains("所有人", StringComparison.Ordinal))
        {
            roles.Add(AppConstants.Role.Parent);
            names.Add("家长");
        }

        if (roles.Count == 0)
        {
            return AiResolveOutcome.Fail("没说清发给谁：学生、家长，还是全部？");
        }

        return AiResolveOutcome.Success(
            [],
            new Dictionary<string, string> { ["接收对象"] = string.Join("、", names) },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["audience"] = JsonSerializer.Serialize(roles)
            });
    }

    /* ───────────────── ② 闸门（以源码状态机为准） ───────────────── */

    /// <summary>
    /// 闸门字典。编码是**状态条件**而不是动作，所以 30 个动作共用这 8 条。
    /// 返回非空字符串 = 拦住，内容是给用户看的原因。
    /// </summary>
    private async Task<string?> GuardAsync(AiTodoDefinition def, AiResolveOutcome resolved)
    {
        foreach (var code in def.Guards)
        {
            var reason = await GuardOneAsync(code, def, resolved);
            if (reason is not null)
            {
                return reason;
            }
        }

        return null;
    }

    private async Task<string?> GuardOneAsync(string code, AiTodoDefinition def, AiResolveOutcome resolved)
    {
        switch (code)
        {
            case "schedule_exists":
            {
                var schedule = await LoadScheduleAsync(resolved);
                return schedule is null ? "这个课次不存在或已删除" : null;
            }

            case "schedule_not_started":
            {
                var schedule = await LoadScheduleAsync(resolved);
                if (schedule is null)
                {
                    return "这个课次不存在或已删除";
                }

                if (schedule.Status == (int)ScheduleStatus.Cancelled)
                {
                    return "这节课已经取消过了";
                }

                if (schedule.Status != (int)ScheduleStatus.Scheduled)
                {
                    return "该课次已开始或已结束，不能再改，请到课表页处理";
                }

                return schedule.StartTime <= DateTime.UtcNow ? "这节课已经到点了，不能再改" : null;
            }

            case "schedule_scheduled":
            {
                var schedule = await LoadScheduleAsync(resolved);
                if (schedule is null)
                {
                    return "这个课次不存在或已删除";
                }

                return schedule.Status == (int)ScheduleStatus.Scheduled
                    ? null
                    : "只有「待上课」的课次才能开始，当前状态不允许";
            }

            case "schedule_in_progress":
            {
                var schedule = await LoadScheduleAsync(resolved);
                if (schedule is null)
                {
                    return "这个课次不存在或已删除";
                }

                return schedule.Status switch
                {
                    (int)ScheduleStatus.InProgress => null,
                    (int)ScheduleStatus.Scheduled => "这节课还没开始，先开始再结束",
                    _ => "这个课次当前状态不能结束"
                };
            }

            case "schedule_started":
            {
                var schedule = await LoadScheduleAsync(resolved);
                if (schedule is null)
                {
                    return "这个课次不存在或已删除";
                }

                return schedule.Status == (int)ScheduleStatus.InProgress
                    ? null
                    : "还没到上课时间（或课次未开始），现在不能签到";
            }

            case "leave_pending":
            {
                resolved.Ids.TryGetValue("leaveRequest", out var id);
                var item = await _leaveRequestRepo.AsQueryable()
                    .Where(x => x.Id == id && x.TenantId == TenantId && x.IsDeleted == false)
                    .FirstAsync();
                return item is null ? "这条请假申请找不到了"
                    : item.Status != (int)LeaveRequestStatus.Pending ? "这条请假已经处理过了"
                    : null;
            }

            case "submission_reviewable":
            {
                resolved.Ids.TryGetValue("submission", out var id);
                var item = await _submissionRepo.AsQueryable()
                    .Where(x => x.Id == id && x.TenantId == TenantId && x.IsDeleted == false)
                    .FirstAsync();
                return item is null ? "这条提交找不到了"
                    : item.Status == (int)SubmissionStatus.Reviewed ? "这次提交已经批改过了，要改请到作业页"
                    : null;
            }

            case "confirmation_pending":
            {
                resolved.Ids.TryGetValue("confirmation", out var id);
                var item = await _parentConfirmationRepo.AsQueryable()
                    .Where(x => x.Id == id && x.TenantId == TenantId && x.IsDeleted == false)
                    .FirstAsync();
                return item is null ? "这条确认单找不到了"
                    : item.Status != (int)ParentConfirmStatus.Pending ? "这条确认单已经处理过了"
                    : null;
            }

            case "homework_open":
            {
                resolved.Ids.TryGetValue("homework", out var id);
                var item = await _homeworkRepo.AsQueryable()
                    .Where(x => x.Id == id && x.TenantId == TenantId && x.IsDeleted == false)
                    .FirstAsync();
                if (item is null)
                {
                    return "这份作业找不到了";
                }

                return item.Status == (int)HomeworkStatus.Closed ? "这份作业已经截止关闭了" : null;
            }

            case "feedback_not_written":
            {
                // 源码事实：CreateClassRecordAsync 是**插入**不是覆盖，
                // 重复执行会给同一课次造出重复学习档案，所以这里必须拦。
                resolved.Ids.TryGetValue("schedule", out var id);
                var exists = await _studyRecordRepo.AsQueryable()
                    .Where(x => x.TenantId == TenantId && x.ScheduleId == id && x.IsDeleted == false)
                    .AnyAsync();
                return exists ? "这节课的反馈已经写过了，要改请到学习档案页修改" : null;
            }

            case "notice_has_content":
            {
                if (string.IsNullOrWhiteSpace(AiActionArgs.Get(_lastArgs, "title"))
                    || string.IsNullOrWhiteSpace(AiActionArgs.Get(_lastArgs, "content")))
                {
                    return "发通知需要标题和正文都写清楚，这条太含糊了，我不发";
                }

                return null;
            }

            default:
                logger.LogWarning("[AI] 未知闸门编码 {Code}（动作 {Action}），已放行", code, def.Code);
                return null;
        }
    }

    /// <summary>闸门里要读原始参数（notice 的标题/正文）；放在字段上避免到处传参</summary>
    private Dictionary<string, string> _lastArgs = new();

    private async Task<Schedule?> LoadScheduleAsync(AiResolveOutcome resolved)
    {
        resolved.Ids.TryGetValue("schedule", out var id);
        if (id <= 0)
        {
            return null;
        }

        return await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == TenantId && x.IsDeleted == false)
            .FirstAsync();
    }

    /* ═══════════════════════ ④ 消费 + ⑤ 执行 ═══════════════════════ */

    /// <summary>
    /// 用户点了「确认执行」。
    ///
    /// 三步：取票（绑定用户）→ 原子消费（防连点）→ 转发原请求（走完整管道）。
    /// 失败时**透出后端闸门原文**，不吞成「操作失败」—— 用户需要知道是规则不允许，不是系统坏了。
    /// </summary>
    public async Task<AiActionReceipt> ConfirmAsync(string ticketId, string conversationKey)
    {
        var ticket = tickets.Get(ticketId);
        if (ticket is null)
        {
            return Fail("这张确认卡已经过期了（5 分钟内有效），重新说一遍我来重做");
        }

        // 票据绑定用户：换个人拿着这张票也点不动
        if (ticket.UserId != CurrentUser.UserId || ticket.TenantId != TenantId)
        {
            return Fail("这张确认卡不是你的，换自己的账号重新发起");
        }

        if (!string.Equals(ticket.ConversationKey, conversationKey, StringComparison.Ordinal))
        {
            return Fail("这张确认卡属于另一个会话，请在那个对话里点确认");
        }

        if (!tickets.TryConsume(ticket))
        {
            return Fail("这张确认卡已经用过了。连点两次只会执行一次，要看结果往上翻那条回执");
        }

        try
        {
            var (ok, message, data) = await ForwardAsync(ticket);
            if (!ok)
            {
                // 失败也要留痕：闸门拦下是「AI 承诺了却没做到」的信号，
                // 不记账就只能靠用户投诉才发现。
                await RecordExecutionAsync(ticket, ok: false, note: message);
                return Fail(message);
            }

            var facts = await RefreshFactsAsync(ticket);
            _ = data;
            await RecordExecutionAsync(ticket, ok: true, note: null);

            return new AiActionReceipt
            {
                Ok = true,
                Action = ticket.Code,
                Message = RenderReceipt(ticket.Receipt, ticket.Facts, facts),
                Facts = facts.Select(x => new AiCardRow { Label = x.Key, Value = x.Value }).ToList(),
                Cards =
                [
                    new AiCard
                    {
                        Type = "receipt",
                        Title = ticket.Title + " · 已完成",
                        Subtitle = ticket.Impact,
                        Tone = "ok",
                        Rows = facts.Select(x => new AiCardRow { Label = x.Key, Value = x.Value }).ToList()
                    }
                ]
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[AI] 执行动作失败：{Code} {Path}", ticket.Code, ticket.Path);
            await RecordExecutionAsync(ticket, ok: false, note: ex.Message);
            return Fail("执行时出错了，请到原页面手动操作一次");
        }
    }

    /// <summary>
    /// 用户点了「不要了」：令牌立刻作废。
    /// 不作废的话它会躺到 5 分钟后仍然可点 —— 那时候用户早就忘了上下文，点了就是误操作。
    /// </summary>
    public bool Cancel(string ticketId, string conversationKey)
    {
        var ticket = tickets.Get(ticketId);
        if (ticket is null || ticket.UserId != CurrentUser.UserId || ticket.TenantId != TenantId)
        {
            return false;
        }

        if (!string.Equals(ticket.ConversationKey, conversationKey, StringComparison.Ordinal))
        {
            return false;
        }

        tickets.Discard(ticketId);
        return true;
    }

    private static AiActionReceipt Fail(string message)
        => new() { Ok = false, Message = message };

    /// <summary>
    /// 确认执行留痕（token 记 0 —— 这一步不碰大模型）。
    ///
    /// <para>为什么要单独记：提问侧只记了「模型提出了这个写意图」，用户点没点确认、
    /// 点了成不成，账本里原本一个字都没有。结果就是「提了 200 次取消课」和
    /// 「真执行了几次」分不开，而这两件事的产品含义完全不同。</para>
    ///
    /// <para>Outcome 用 executed / failed 与提问侧的 ok / blocked / degraded 分开，
    /// 汇总时才能不把执行流水的 PlannerMs=0 混进平均耗时。</para>
    /// </summary>
    private async Task RecordExecutionAsync(AiActionTicket ticket, bool ok, string? note)
    {
        await usage.RecordAsync(new AiUsageRecord
        {
            ConversationKey = ticket.ConversationKey,
            Role = Role,
            ActionCode = ticket.Code,
            ActionExecuted = ok,
            IntentCount = 0,
            PlannerMs = 0,
            Usage = AiUsage.Zero,
            LocalOnly = false,
            Outcome = ok ? "executed" : "failed",
            Note = note
        });
    }

    /// <summary>
    /// 以当前用户身份转发原请求。
    ///
    /// 这里刻意走 HTTP 而不是直接调 service：<c>[OperationLog]</c> 挂在 Controller action 上，
    /// <c>CurrentUser</c> 从 JWT claims 解析 —— 带上原请求的 Authorization 头，
    /// 权限校验、操作日志、状态机闸门就全都照常生效。
    /// </summary>
    private async Task<(bool Ok, string Message, object? Data)> ForwardAsync(AiActionTicket ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket.Path) ||
            !ticket.Path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            ticket.Path.Contains("://", StringComparison.Ordinal) ||
            ticket.Path.Contains("..", StringComparison.Ordinal))
        {
            return (false, "非法的内部转发路径", null);
        }

        var baseUrl = config["Ai:SelfBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            // 防御 Host 头伪造导致的 SSRF / Token 泄露：强制回环本机监听端口，绝不信任 Request.Host
            var localPort = http.HttpContext?.Connection.LocalPort ?? 0;
            baseUrl = localPort > 0 ? $"http://127.0.0.1:{localPort}" : "http://127.0.0.1:5111";
        }
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsedUri) ||
                 parsedUri.Scheme is not ("http" or "https"))
        {
            return (false, "Ai:SelfBaseUrl 配置无效", null);
        }

        var client = httpFactory.CreateClient(nameof(AiActionService));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(
            Math.Clamp(config.GetValue("Ai:ActionTimeoutSeconds", 15), 5, 60)));

        using var req = new HttpRequestMessage(new HttpMethod(ticket.Method), baseUrl.TrimEnd('/') + ticket.Path);

        var authorization = http.HttpContext?.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrWhiteSpace(authorization))
        {
            req.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        if (!string.IsNullOrWhiteSpace(ticket.Body) && ticket.Method is not "DELETE")
        {
            req.Content = new StringContent(ticket.Body, Encoding.UTF8, "application/json");
        }

        try
        {
            using var res = await client.SendAsync(req, cts.Token);
            var body = await res.Content.ReadAsStringAsync(cts.Token);

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = doc.RootElement;

            var code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : -1;
            var msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()
                : null;

            if (res.IsSuccessStatusCode && code == 0)
            {
                return (true, msg ?? "ok", null);
            }

            // 后端闸门原文必须透出：「该课次已开始，不能取消」和「操作失败」是两件事
            var reason = string.IsNullOrWhiteSpace(msg) ? $"接口返回 {res.StatusCode}" : msg!;
            logger.LogWarning("[AI] 动作被后端拦下：{Code} {Path} → {Reason}", ticket.Code, ticket.Path, reason);
            return (false, reason, null);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("[AI] 动作转发超时：{Path}", ticket.Path);
            return (false, "后端响应超时，请稍后到原页面确认一下结果", null);
        }
    }

    /// <summary>执行后回查真实状态：回执显示的是**数据库现在是什么样**，不是用户说了什么</summary>
    private async Task<Dictionary<string, string>> RefreshFactsAsync(AiActionTicket ticket)
    {
        var facts = new Dictionary<string, string>();

        if (ticket.Path.Contains("/api/schedules/", StringComparison.Ordinal))
        {
            var idText = ticket.Path.Split('/').LastOrDefault(x => long.TryParse(x, out _));
            if (long.TryParse(idText, out var scheduleId))
            {
                var schedule = await _scheduleRepo.AsQueryable()
                    .Where(x => x.Id == scheduleId && x.TenantId == TenantId)
                    .FirstAsync();

                if (schedule is not null)
                {
                    facts["当前状态"] = StatusText(schedule.Status);
                    facts["课次"] = Label(schedule, null);
                }
            }
        }

        if (ticket.Path.StartsWith("/api/homeworks", StringComparison.Ordinal))
        {
            facts["作业"] = ticket.Facts.TryGetValue("作业", out var hw) ? hw
                : ticket.Facts.TryGetValue("标题", out var title) ? title : "已处理";
        }

        if (facts.Count == 0)
        {
            foreach (var (key, value) in ticket.Facts)
            {
                facts[key] = value;
            }

            facts["执行结果"] = "已生效";
        }

        return facts;
    }

    private static string RenderReceipt(string? template, Dictionary<string, string> facts, Dictionary<string, string> refreshed)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return "已完成";
        }

        var merged = new Dictionary<string, string>(facts);
        foreach (var (key, value) in refreshed)
        {
            merged[key] = value;
        }

        var result = template;
        foreach (var (key, value) in merged)
        {
            result = result.Replace("{" + key + "}", value, StringComparison.Ordinal);
        }

        return result;
    }

    /* ───────────────── 查询辅助 ───────────────── */

    private sealed record ScheduleHit(
        long Id,
        DateTime StartTime,
        DateTime EndTime,
        int Status,
        string CourseName,
        string? Location,
        List<long> StudentIds,
        List<string> StudentNames)
    {
        public Dictionary<string, string> Facts() => new()
        {
            ["课次"] = LabelLocal(AiClock.ToLocal(StartTime), CourseName),
            ["课程"] = CourseName,
            ["时间"] = AiTimeExpr.Human(AiClock.ToLocal(StartTime)),
            ["学员"] = StudentNames.Count == 0 ? "（无）" : string.Join("、", StudentNames),
            ["状态"] = StatusText(Status)
        };
    }

    private sealed record Lookup<T>(T? Item, string? Problem, List<string> Candidates) where T : class
    {
        public static Lookup<T> Hit(T item, List<string>? candidates = null)
            => new(item, null, candidates ?? []);

        public static Lookup<T> Miss(string problem, List<string>? candidates = null)
            => new(default, problem, candidates ?? []);
    }

    /// <summary>
    /// 找课次：时间窗 → 学生过滤 → 唯一性。
    /// 默认窗口是「今天起 7 天」；给了具体日期就收窄到那一天。
    /// </summary>
    private async Task<(List<ScheduleHit> Items, string? Problem, List<string> Candidates)> FindSchedulesAsync(
        Dictionary<string, string> args)
    {
        // 键的顺序不是随手排的：prompt 告诉模型「args 的键用：课次、原因」，
        // 于是「取消这周三的课」拿到的是 schedule=这周三的课（课次→schedule 归一），
        // 而这里早先只读 time —— 解析器看到的永远是空字符串，回给用户的却是
        // 「这两天没找到符合条件的课次」：明明说了周三，答得像没听懂日期。
        // 所以「要动哪一节课」这个语义以 schedule 为准，time/date 只是它缺失时的兜底；
        // 「+time」类动作（改时间、新建）的新时间依旧单独从 time 取，不受影响。
        var timeText = AiActionArgs.Get(args, "schedule", "time", "date");
        var day = AiTimeExpr.ParseDay(timeText);
        var from = (day ?? AiClock.LocalToday).Date;
        var to = from.AddDays(day is null ? 7 : 1);

        // 「取消这节课」这种不带时间的说法，只在最近两天里找，避免把下周的课误当成本节课
        if (day is null)
        {
            from = AiClock.LocalToday.Date;
            to = from.AddDays(2);
        }

        var query = _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.IsDeleted == false
                                               && x.StartTime >= AiClock.ToUtc(from)
                                               && x.StartTime < AiClock.ToUtc(to)
                                               && x.Status != (int)ScheduleStatus.Cancelled);

        if (CurrentUser.Roles.Any(r => r is AppConstants.Role.Teacher or AppConstants.Role.TenantAdmin
                or AppConstants.Role.SuperAdmin))
        {
            if (CurrentUser.TeacherId is { } teacherId)
            {
                query = query.Where(x => x.TeacherId == teacherId);
            }
        }
        else if (CurrentUser.StudentId is { } studentId)
        {
            var mine = await _scheduleStudentRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.StudentId == studentId && x.IsDeleted == false)
                .Select(x => x.ScheduleId)
                .ToListAsync();
            query = query.Where(x => mine.Contains(x.Id));
        }
        else
        {
            var children = await MyChildStudentIdsAsync();
            var theirs = await _scheduleStudentRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.IsDeleted == false && children.Contains(x.StudentId))
                .Select(x => x.ScheduleId)
                .ToListAsync();
            query = query.Where(x => theirs.Contains(x.Id));
        }

        var schedules = await query.OrderBy(x => x.StartTime).Take(30).ToListAsync();

        // 学生过滤
        var studentFilter = AiActionArgs.Get(args, "student");
        if (studentFilter is not null && schedules.Count > 0)
        {
            var filtered = new List<Schedule>();
            foreach (var item in schedules)
            {
                var names = await RawStudentNamesAsync(item.Id);
                if (names.Any(n => n.Contains(studentFilter, StringComparison.Ordinal)))
                {
                    filtered.Add(item);
                }
            }

            schedules = filtered;
        }

        // 时刻过滤：说了「下午三点」就只留三点那一节
        var clock = AiTimeExpr.Parse(timeText);
        if (clock is not null)
        {
            var exact = schedules.Where(x =>
            {
                var local = AiClock.ToLocal(x.StartTime);
                return local.Hour == clock.Value.Hour && Math.Abs(local.Minute - clock.Value.Minute) <= 30;
            }).ToList();

            if (exact.Count > 0)
            {
                schedules = exact;
            }
        }

        if (schedules.Count == 0)
        {
            return ([], day is null ? "这两天没找到符合条件的课次" : $"{day.Value:M月d日}没有找到符合条件的课次", []);
        }

        if (schedules.Count == 1)
        {
            var one = await ToHitAsync(schedules[0]);
            return ([one], null, []);
        }

        var hits = new List<ScheduleHit>();
        foreach (var item in schedules.Take(5))
        {
            hits.Add(await ToHitAsync(item));
        }

        return ([], "符合条件的课次不止一节，说清楚是哪一节", hits.Select(x => x.Facts()["课次"]).ToList());
    }

    private async Task<ScheduleHit> ToHitAsync(Schedule schedule)
    {
        var course = await _courseRepo.AsQueryable()
            .Where(x => x.Id == schedule.CourseId && x.TenantId == TenantId)
            .FirstAsync();

        var studentIds = await _scheduleStudentRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.ScheduleId == schedule.Id && x.IsDeleted == false)
            .Select(x => x.StudentId)
            .ToListAsync();

        var names = await RawStudentNamesAsync(schedule.Id);

        return new ScheduleHit(
            schedule.Id,
            schedule.StartTime,
            schedule.EndTime,
            schedule.Status,
            course?.CourseName ?? "（课程已删）",
            schedule.Location,
            studentIds,
            names);
    }

    private async Task<List<string>> ScheduleStudentNamesAsync(long scheduleId) => await RawStudentNamesAsync(scheduleId);

    private async Task<List<string>> RawStudentNamesAsync(long scheduleId)
    {
        var ids = await _scheduleStudentRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.ScheduleId == scheduleId && x.IsDeleted == false)
            .Select(x => x.StudentId)
            .ToListAsync();

        if (ids.Count == 0)
        {
            return [];
        }

        return await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && ids.Contains(x.Id) && x.IsDeleted == false)
            .Select(x => x.RealName)
            .ToListAsync();
    }

    private async Task<Lookup<Course>> FindCourseAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Lookup<Course>.Miss("要指定是哪门课程");
        }

        var query = _courseRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.IsDeleted == false);

        if (CurrentUser.TeacherId is { } teacherId)
        {
            query = query.Where(x => x.TeacherId == teacherId);
        }

        var items = await query.Take(50).ToListAsync();
        var matched = items.Where(x => x.CourseName.Contains(name, StringComparison.Ordinal)
                                       || name.Contains(x.CourseName, StringComparison.Ordinal)).ToList();

        if (matched.Count == 0)
        {
            return Lookup<Course>.Miss($"没找到课程「{name}」", items.Take(5).Select(x => x.CourseName).ToList());
        }

        if (matched.Count > 1)
        {
            return Lookup<Course>.Miss($"「{name}」对上了多门课程，说清是哪一门",
                matched.Take(5).Select(x => x.CourseName).ToList());
        }

        return Lookup<Course>.Hit(matched[0]);
    }

    private async Task<Lookup<List<Student>>> FindStudentsAsync(string? names)
    {
        if (string.IsNullOrWhiteSpace(names))
        {
            return Lookup<List<Student>>.Miss("要指定给哪些学员");
        }

        var all = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.IsDeleted == false)
            .Take(200)
            .ToListAsync();

        var parts = names.Split(['、', ',', '，', ' ', '和'], StringSplitOptions.RemoveEmptyEntries);
        var hit = new List<Student>();

        foreach (var part in parts)
        {
            var matched = all.Where(x => x.RealName.Contains(part, StringComparison.Ordinal)).ToList();
            if (matched.Count == 1)
            {
                if (hit.All(x => x.Id != matched[0].Id))
                {
                    hit.Add(matched[0]);
                }

                continue;
            }

            if (matched.Count == 0)
            {
                return Lookup<List<Student>>.Miss($"没找到学员「{part}」");
            }

            return Lookup<List<Student>>.Miss($"「{part}」对上了好几个学员，写全名",
                matched.Take(5).Select(x => x.RealName).ToList());
        }

        return Lookup<List<Student>>.Hit(hit);
    }

    private async Task<List<long>> MyChildStudentIdsAsync()
    {
        if (CurrentUser.StudentId is { } studentId)
        {
            return [studentId];
        }

        if (CurrentUser.UserId <= 0)
        {
            return [];
        }

        var parentId = await _parentRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.UserId == CurrentUser.UserId && x.IsDeleted == false)
            .Select(x => x.Id)
            .FirstAsync();

        if (parentId <= 0)
        {
            return [];
        }

        return await _parentStudentRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.ParentId == parentId && x.IsDeleted == false)
            .Select(x => x.StudentId)
            .ToListAsync();
    }

    /// <summary>「批了 / 驳回 / 同意 / 拒绝」→ true/false（结论是二值的，不能靠猜）</summary>
    private static bool? ReadConclusion(Dictionary<string, string> args)
    {
        var text = (AiActionArgs.Get(args, "conclusion") ?? string.Empty) + "|" +
                   (AiActionArgs.Get(args, "reason") ?? string.Empty);

        if (text.Contains("驳回", StringComparison.Ordinal) || text.Contains("拒绝", StringComparison.Ordinal)
                                                           || text.Contains("不同意", StringComparison.Ordinal)
                                                           || text.Contains("不批", StringComparison.Ordinal))
        {
            return false;
        }

        if (text.Contains("同意", StringComparison.Ordinal) || text.Contains("批准", StringComparison.Ordinal)
                                                           || text.Contains("通过", StringComparison.Ordinal)
                                                           || text.Contains("批", StringComparison.Ordinal))
        {
            return true;
        }

        return null;
    }

    /* ───────────────── 模板渲染 ───────────────── */

    private static string RenderPath(string template, Dictionary<string, long> ids)
    {
        var result = template;
        foreach (var (key, value) in ids)
        {
            result = result.Replace("{id:" + key + "}", value.ToString(), StringComparison.Ordinal);
        }

        return result;
    }

    /// <summary>
    /// 渲染请求体。
    /// <c>{arg:k}</c> 取合并值（解析器计算值优先）/ 自动 JSON 转义；
    /// <c>{num:k}</c> 输出裸数字；<c>{raw:k}</c> 输出已序列化的 JSON 片段。
    /// 值缺失时不产出非法 JSON —— 直接给出原因让上层退化成反问。
    /// </summary>
    private (string? Json, string? BlockReason) RenderBody(
        string? template,
        AiResolveOutcome resolved,
        Dictionary<string, string> args)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return (null, null);
        }

        var merged = new Dictionary<string, string>(args, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in resolved.Values)
        {
            merged[key] = value;
        }

        foreach (var (key, value) in resolved.Ids)
        {
            merged[key] = value.ToString();
        }

        _lastArgs = merged;

        var result = template;
        var block = (string?)null;

        result = ReplacePlaceholders(result, "arg:", key =>
        {
            if (!merged.TryGetValue(key, out var value))
            {
                block ??= $"缺参数「{AiActionArgs.Label(key)}」，补齐后再执行";
                return null;
            }

            return JsonSerializer.Serialize(value).Trim('"');
        });

        result = ReplacePlaceholders(result, "num:", key =>
        {
            if (!merged.TryGetValue(key, out var value) || !decimal.TryParse(value, out _))
            {
                block ??= $"「{AiActionArgs.Label(key)}」不是有效数字";
                return null;
            }

            return value;
        });

        result = ReplacePlaceholders(result, "raw:", key =>
        {
            if (!merged.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                block ??= $"缺参数「{AiActionArgs.Label(key)}」，补齐后再执行";
                return null;
            }

            return value;
        });

        return block is null ? (result, null) : (null, block);
    }

    private static string ReplacePlaceholders(string input, string prefix, Func<string, string?> valueOf)
    {
        var result = input;
        var start = result.IndexOf("{" + prefix, StringComparison.Ordinal);

        while (start >= 0)
        {
            var end = result.IndexOf('}', start);
            if (end < 0)
            {
                break;
            }

            var key = result[(start + 1 + prefix.Length)..end];
            var value = valueOf(key) ?? string.Empty;
            result = result[..start] + value + result[(end + 1)..];
            start = result.IndexOf("{" + prefix, StringComparison.Ordinal);
        }

        return result;
    }

    /* ───────────────── 文案 ───────────────── */

    private static string Label(Schedule? schedule, string? courseName)
    {
        if (schedule is null)
        {
            return "（课次已删）";
        }

        return LabelLocal(AiClock.ToLocal(schedule.StartTime), courseName);
    }

    /// <summary>
    /// 渲染「10月28日 14:00 课程名」。
    ///
    /// <para>参数**必须是本地时间**，所以方法名带 Local —— 早先它叫 <c>Label(DateTime,…)</c>，
    /// 与 <c>Label(Schedule,…)</c> 同形参个数，编译器会默默选中它：
    /// <c>Facts()</c> 里传了裸 UTC，于是候选卡片上的时间比用户看到的课表早 8 小时
    /// （「10月25日 18:00」其实是本地 10月26日 02:00）。同一条记录，</para>
    /// <para>「课次」那行显示 UTC、「时间」那行显示本地，两张卡自相矛盾。
    /// 改名后传错编译时就得多想一下，而不是运行时静默漂移。</para>
    /// </summary>
    private static string LabelLocal(DateTime localStart, string? courseName)
        => $"{localStart:M月d日 HH:mm} {courseName ?? string.Empty}".Trim();

    private static string StatusText(int status) => status switch
    {
        (int)ScheduleStatus.Scheduled => "待上课",
        (int)ScheduleStatus.InProgress => "进行中",
        (int)ScheduleStatus.Completed => "已完成",
        (int)ScheduleStatus.Cancelled => "已取消",
        _ => "未知"
    };
}
