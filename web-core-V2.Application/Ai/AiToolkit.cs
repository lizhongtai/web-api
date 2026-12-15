using System.Globalization;
using SqlSugar;
using web_core_V2.Application.Attendances;
using web_core_V2.Application.Courses;
using web_core_V2.Application.Homeworks;
using web_core_V2.Application.Parents;
using web_core_V2.Application.Schedules;
using web_core_V2.Application.Statistics;
using web_core_V2.Application.Students;
using web_core_V2.Application.Study;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Application.Ai;

/// <summary>工具执行结果（已渲染成卡片，前端不需要二次加工）</summary>
public sealed class AiToolResult
{
    public string Reply { get; set; } = string.Empty;

    public List<AiCard> Cards { get; set; } = [];

    public List<string> Suggestions { get; set; } = [];

    /// <summary>数据为空（用于让服务层换一种措辞）</summary>
    public bool Empty { get; set; }

    /// <summary>
    /// 本次查询「实际理解成什么」，回显给用户的一句话。
    /// 例：<c>课次 · 本周 10-19~10-25 · 按课程分组</c>。
    ///
    /// 存在理由：答非所问里最常见的形态是「数字是真的、范围是错的」——
    /// 用户拿到一个数，没法判断它问的是不是自己问的那件事。
    /// 把理解结果写出来，错的当场就能看见，也不用逐个猜提问方式。
    /// </summary>
    public string? Interpretation { get; set; }
}

/// <summary>
/// 只读工具执行器。
///
/// 设计原则：
///   1. **只读**：本类只调用各业务 Service 的 Get* 方法，不 import 任何写方法；
///   2. **不越权**：每个学生维度查询先过 <see cref="IDataScopeService.CanAccessStudentAsync"/>，
///      即使下游 Service 漏校验，这里也挡一层；
///   3. **不编造**：查不到就返回空态文案，绝不用示例数据填充。
/// </summary>
public sealed partial class AiToolkit(
    IDataScopeService dataScope,
    IScheduleAppService schedule,
    IStudentAppService students,
    IHomeworkAppService homework,
    IAttendanceAppService attendance,
    IParentAppService parents,
    ICourseAppService courses,
    StatisticsService statistics,
    IStudyAppService study,
    ILogger<AiToolkit> logger,
    IRepository<ParentStudent> parentStudentRepo,
    IRepository<Schedule> scheduleRepo,
    IRepository<Student> studentRepo) : IScoped
{
    private readonly IDataScopeService _dataScope = dataScope;
    private readonly IRepository<ParentStudent> _parentStudentRepo = parentStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo = scheduleRepo;
    private readonly IRepository<Student> _studentRepo = studentRepo;

    /* ───────────────────────── 入口 ───────────────────────── */

    /// <summary>
    /// 取一个**当前账号看得见**的真实学员姓名，仅用于「建议问法」的示例。
    /// 一个都没有时返回 null，调用方改用不需要姓名的问法。
    ///
    /// 挑人的顺序有讲究：同租户里常有刚建档、还没报课的试听学员，
    /// 拿他当示例，用户点一下只会得到「他还没有报任何课程」——示例应该落到有数据的人身上。
    /// </summary>
    public async Task<string?> SampleStudentNameAsync()
    {
        var self = await DefaultStudentAsync();
        if (self is not null)
        {
            return self.RealName;
        }

        if (!CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            return null;
        }

        var page = await students.GetPagedAsync(new StudentQueryInput { Page = 1, PageSize = 50 });
        var best = page.Items
            .Where(x => !string.IsNullOrWhiteSpace(x.RealName))
            .OrderByDescending(x => x.RemainingHours)
            .FirstOrDefault();

        return best?.RealName;
    }

    public async Task<AiToolResult> RunAsync(string toolName, Dictionary<string, string> args, CancellationToken ct = default)
    {
        var def = AiCatalog.FindTool(toolName);
        var role = PrimaryRole();

        if (def is null || !def.Roles.Contains(role))
        {
            return Empty("这个我查不了。你可以问课表、课时、出勤、作业这几类。");
        }

        // 只读工具也必须过一遍占位值归一化。
        //
        // 这里是长期漏掉的一处：`AiActionArgs.Normalize` 原本只有代办路径
        // （AiActionService:70）调用，只读工具直接读原始 args。于是「这个月我出勤怎么样」
        // 里模型把学生填成 STUDENT（想表达「我自己」），走到 ResolveStudentAsync 变成一个
        // 叫 STUDENT 的真人去查库，答成「没找到叫 STUDENT 的学生」——
        // 同一套占位判定，两条路径必须共用，否则修了写动作还是会在查询上复发。
        args = AiActionArgs.Normalize(args);

        // 实参必须落日志。只读工具原先一条也没有，于是「明天有几节课」答成「今天没有排课」时，
        // 完全没法区分是「模型没填 date」还是「填了但解析器不认」—— 只能靠读代码猜。
        // 这条 Information 级别的日志是唯一能一眼看穿的手段（Debug 会被 Console sink 吞掉）。
        logger.LogInformation("[AI-TOOL] {Tool} => {Args}", toolName,
            args.Count == 0 ? "（无参数）" : string.Join(" | ", args.Select(kv => kv.Key + "=" + kv.Value)));

        return toolName switch
        {
            "teacher_overview" => await TeacherOverviewAsync(),
            // 组合查询：实体 + 指标 + 过滤 + 分组。具体工具表达不了的那些问法
            //（谁课时最少、每门课各几节、作业提交率）都走这里，不用为每种问法加工具。
            "query" => await QueryAsync(args),
            // 同时回退读 time：AiActionArgs.Canonical 会把中文「日期」归一到 time
            //（那是为了代办的时间参数），只读 date 会让归一化后的值掉在地上。
            "today_schedule" => await DayScheduleAsync(Get(args, "date") ?? AiActionArgs.Get(args, "time")),
            "range_schedule" => await RangeScheduleAsync(Get(args, "range"), Get(args, "from"), Get(args, "to"), Get(args, "student")),
            "student_hours" => await StudentHoursAsync(Get(args, "student")),
            "student_attendance" => await StudentAttendanceAsync(Get(args, "student"), Get(args, "range")),
            "student_homework" => await StudentHomeworkAsync(Get(args, "student")),
            "student_feedback" => await StudentFeedbackAsync(Get(args, "student")),
            "homework_board" => await HomeworkBoardAsync(Get(args, "status")),
            "leave_board" => await LeaveBoardAsync(),
            "course_list" => await CourseListAsync(),
            "student_list" => await StudentListAsync(),
            "parent_children" => await ParentChildrenAsync(),
            "my_dashboard" => await MyDashboardAsync(),
            _ => Empty("这个我还没学会。换一种问法试试？")
        };
    }

    /* ───────────────────────── 老师视角 ───────────────────────── */

    private async Task<AiToolResult> TeacherOverviewAsync()
    {
        var dash = await statistics.GetTeacherDashboardAsync();
        var next = dash.NextSchedule;

        // 第一段不带句号：后面要接「，还有 N 件事」。原来这里写死了「今天没有排课。」，
        // 拼出来就是「今天没有排课。，还有 5 件事待处理。」——一个句号一个逗号连在一起。
        var reply = dash.TodayCourseCount == 0
            ? "今天没有排课"
            : $"今天 {dash.TodayCourseCount} 节课";

        if (next is not null)
        {
            reply += $"，下一节是 {Local(next.StartTime):HH:mm} 的《{next.CourseName}》";
        }

        var pending = dash.PendingHomeworkCount + dash.PendingLeaveCount + dash.PendingAttendanceCount;
        reply += pending > 0 ? $"，还有 {pending} 件事待处理。" : "，目前没有待处理事项。";

        var card = new AiCard
        {
            Type = "metric",
            Title = "今天",
            Big = dash.TodayCourseCount.ToString(CultureInfo.InvariantCulture),
            BigUnit = "节课",
            Tone = dash.TodayCourseCount > 0 ? "brand" : "mute",
            Subtitle = next is null ? "没有待上的课" : $"下一节 {Local(next.StartTime):HH:mm} · {next.CourseName}",
            Rows =
            [
                new() { Label = "待批作业", Value = dash.PendingHomeworkCount.ToString(CultureInfo.InvariantCulture), Tone = dash.PendingHomeworkCount > 0 ? "warn" : "mute" },
                new() { Label = "待审批请假", Value = dash.PendingLeaveCount.ToString(CultureInfo.InvariantCulture), Tone = dash.PendingLeaveCount > 0 ? "warn" : "mute" },
                new() { Label = "待处理考勤", Value = dash.PendingAttendanceCount.ToString(CultureInfo.InvariantCulture), Tone = dash.PendingAttendanceCount > 0 ? "warn" : "mute" }
            ]
        };

        var result = new AiToolResult
        {
            Reply = reply,
            Suggestions = ["看一下今天的课表", "有哪些作业还没批", "有多少请假待审批"]
        };

        result.Cards.Add(card);

        if (dash.TodaySchedules.Count > 0)
        {
            result.Cards.Add(ScheduleListCard("今日课程", dash.TodaySchedules, 6));
        }

        return result;
    }

    private async Task<AiToolResult> DayScheduleAsync(string? dateText)
    {
        var day = ParseDay(dateText) ?? AiClock.LocalToday;
        var items = await LoadSchedulesAsync(day, day.AddDays(1));

        var label = DateLabel(day);
        if (items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = $"{label}没有排课。",
                // 必须显式给回显：这个工具的标题是「今天的课」，但查的可以是明天。
                // 不设就会落到兜底的「今天的课 · 时间 明天」——一句话里自相矛盾，
                // 用户看到只会以为它理解错了（实际数据是对的）。
                Interpretation = $"{label}的课 · 无",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = label, Subtitle = "这一天是空的" }],
                Suggestions = ["看一下明天的课", "这周课表给我看看"]
            };
        }

        var first = items[0];
        return new AiToolResult
        {
            Reply = $"{label}有 {items.Count} 节课，最早一节是 {Local(first.StartTime):HH:mm} 的《{first.CourseName}》。",
            Interpretation = $"{label}的课 · {items.Count} 节",
            Cards = [ScheduleListCard(label + "的课", items, 10)],
            Suggestions = ["这周课表给我看看", "有哪些作业还没批"]
        };
    }

    /// <summary>
    /// 时间段课表。支持按学生收窄 —— 「那他这周的课呢」这类追问在上文里只有指代，
    /// 模型会正确解析出 student=张三，但工具原本不接这个参数，于是答出老师整周的课：
    /// 数字是真的，对象是错的。参数既然已经在 args 里，就别让它掉在地上。
    /// </summary>
    private async Task<AiToolResult> RangeScheduleAsync(string? rangeText, string? fromText, string? toText, string? studentName)
    {
        // 认不出的 range（模型的 this_weekend、下下季度…）按课表的默认范围「这周」算，
        // 而 Interpretation 直接用**解析出来的标签**而不是原始入参 ——
        // 回显必须陈述真正执行的范围，否则它自己就在撒谎。
        var (from, to, label) = ParseRange(rangeText, fromText, toText, "this_week");

        long? studentId = null;
        if (!string.IsNullOrWhiteSpace(studentName))
        {
            var (hit, candidates) = await ResolveStudentAsync(studentName);
            if (hit is null)
            {
                return UnresolvedStudent(studentName, candidates, "课表");
            }

            studentId = hit.Id;
            label = $"{hit.RealName}{label}";
        }

        var items = await LoadSchedulesAsync(from, to, studentId);

        if (items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = $"{label}没有排课。",
                Interpretation = $"时间段课表 · {label}",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = label, Subtitle = "这个范围里没有课次" }],
                Suggestions = ["看一下今天的课", "这周课表给我看看"]
            };
        }

        var byDay = items.GroupBy(x => Local(x.StartTime).Date).Count();
        return new AiToolResult
        {
            Reply = $"{label}共 {items.Count} 节课，分布在 {byDay} 天。",
            Interpretation = $"时间段课表 · {label}",
            Cards = [ScheduleListCard(label + "的课表", items, 12)],
            Suggestions = ["今天有几节课", "有哪些作业还没批"]
        };
    }

    private async Task<AiToolResult> HomeworkBoardAsync(string? status)
    {
        var page = await homework.GetPagedAsync(new HomeworkQueryInput { Page = 1, PageSize = 20 });
        var items = page.Items;

        var pendingReview = items.Where(x => x.SubmittedCount > 0).ToList();
        var target = string.IsNullOrWhiteSpace(status) || status.Contains("待批", StringComparison.Ordinal)
            ? pendingReview
            : items;

        if (items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = "还没有布置过作业。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = "作业", Subtitle = "还没有作业记录" }],
                Suggestions = ["我要布置作业"]
            };
        }

        var card = new AiCard
        {
            Type = "list",
            Title = "最近作业",
            Subtitle = $"共 {page.Total} 份，其中 {pendingReview.Count} 份已有提交待批",
            Rows = target.Take(8).Select(x => new AiCardRow
            {
                Label = x.Title,
                Value = $"{x.SubmittedCount}/{x.StudentCount}",
                Hint = x.Deadline is null ? x.CourseName : $"{x.CourseName} · {Local(x.Deadline.Value):M月d日} 截止",
                Tone = x.SubmittedCount >= x.StudentCount && x.StudentCount > 0 ? "ok" : "mute"
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = $"最近有 {page.Total} 份作业，{pendingReview.Count} 份已经有人提交、可以批改了。",
            Cards = [card],
            Suggestions = ["看一下今天有几节课", "我要布置作业"]
        };
    }

    private async Task<AiToolResult> LeaveBoardAsync()
    {
        var page = await schedule.GetLeaveRequestsAsync(new PagedRequest { Page = 1, PageSize = 20 }, 1);

        if (page.Items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = "目前没有待审批的请假。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = "请假审批", Subtitle = "没有待处理的申请" }],
                Suggestions = ["今天有几节课"]
            };
        }

        var card = new AiCard
        {
            Type = "list",
            Title = "待审批请假",
            Subtitle = $"共 {page.Total} 条",
            Rows = page.Items.Take(8).Select(x => new AiCardRow
            {
                Label = x.StudentName,
                Value = string.IsNullOrWhiteSpace(x.Reason) ? "未填原因" : x.Reason!,
                Hint = Local(x.CreatedTime).ToString("M月d日 HH:mm", CultureInfo.InvariantCulture),
                Tone = "warn"
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = $"有 {page.Total} 条请假等着审批。",
            Cards = [card],
            Suggestions = ["今天有几节课", "看一下这周的课表"]
        };
    }

    private async Task<AiToolResult> CourseListAsync()
    {
        var page = await courses.GetPagedAsync(new CourseQueryInput { Page = 1, PageSize = 50 });

        if (page.Items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = "还没有课程。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = "课程", Subtitle = "还没有建课程" }],
                Suggestions = ["今天有几节课"]
            };
        }

        var card = new AiCard
        {
            Type = "list",
            Title = "我的课程",
            Subtitle = $"共 {page.Total} 门",
            Rows = page.Items.Take(10).Select(x => new AiCardRow
            {
                Label = x.CourseName,
                Value = $"{x.StudentCount} 人",
                Hint = x.DurationMinutes > 0 ? $"每节 {x.DurationMinutes} 分钟" : null
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = $"你目前带了 {page.Total} 门课。",
            Cards = [card],
            Suggestions = ["今天有几节课", "这周课表给我看看"]
        };
    }

    /* ───────────────────────── 学生维度 ───────────────────────── */

    /// <summary>
    /// 名下学员的清单与人数。
    ///
    /// 这张卡片存在的理由：问「我有几个学生」时，目录里若没有对应能力，
    /// 模型只能去抓最接近的 course_list，于是答「你目前带了 2 门课」——
    /// 数字是真的，答的却是另一件事。**能力缺口本身就会制造答非所问。**
    ///
    /// 可见范围交给 <see cref="ResolvableStudentsAsync"/> 按角色收死（老师=花名册、
    /// 家长=孩子、学生=本人），所以这里不需要再判一次角色。
    /// </summary>
    private async Task<AiToolResult> StudentListAsync()
    {
        var list = await ResolvableStudentsAsync();

        if (list.Count == 0)
        {
            return new AiToolResult
            {
                Reply = "你的花名册上还没有学员。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = "我的学员", Subtitle = "还没有绑定学员" }],
                Suggestions = ["今天有几节课", "我带了哪些课"]
            };
        }

        var card = new AiCard
        {
            Type = "list",
            Title = "我的学员",
            Subtitle = $"共 {list.Count} 人",
            Rows = list.Take(10).Select(x => new AiCardRow
            {
                Label = x.RealName,
                Value = x.StudentNo ?? string.Empty
            }).ToList()
        };

        var more = list.Count > 10 ? $"，上面只列了前 10 位" : string.Empty;
        var first = list[0].RealName;

        var suggestions = string.IsNullOrWhiteSpace(first)
            ? new List<string> { "今天有几节课", "有哪些作业还没批" }
            : [$"{first}还剩多少课时", $"{first}这个月出勤怎么样"];

        return new AiToolResult
        {
            Reply = $"你的花名册上有 {list.Count} 名学生{more}。",
            Cards = [card],
            Suggestions = suggestions
        };
    }

    private async Task<AiToolResult> StudentHoursAsync(string? studentName)
    {
        var (hit, candidates) = await ResolveStudentAsync(studentName);

        if (hit is null)
        {
            return UnresolvedStudent(studentName, candidates, "课时");
        }

        if (!await _dataScope.CanAccessStudentAsync(hit.Id))
        {
            return Forbidden(hit.RealName);
        }

        var detail = await students.GetAsync(hit.Id);
        var list = detail.Courses;

        if (list.Count == 0)
        {
            return new AiToolResult
            {
                Reply = $"{detail.RealName}还没有报任何课程。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = detail.RealName, Subtitle = "没有在读课程" }]
            };
        }

        var total = list.Sum(x => x.RemainingHours);
        var low = list.Where(x => x.RemainingHours <= 4).ToList();

        var reply = $"{detail.RealName}还剩 {Trim(total)} 课时（{list.Count} 门课）。";
        if (low.Count > 0)
        {
            reply += $"{low[0].CourseName}只剩 {Trim(low[0].RemainingHours)} 课时，建议提醒续费。";
        }

        return new AiToolResult
        {
            Reply = reply,
            Cards =
            [
                new AiCard
                {
                    Type = "metric",
                    Title = detail.RealName,
                    Big = Trim(total),
                    BigUnit = "课时",
                    Tone = low.Count > 0 ? "warn" : "ok",
                    Subtitle = $"{detail.Grade ?? "未填年级"} · {list.Count} 门在读"
                },
                new AiCard
                {
                    Type = "list",
                    Title = "按课程",
                    Rows = list.Select(x => new AiCardRow
                    {
                        Label = x.CourseName,
                        Value = Trim(x.RemainingHours) + " 课时",
                        Hint = x.Subject,
                        Tone = x.RemainingHours <= 4 ? "warn" : "ok"
                    }).ToList()
                }
            ],
            Suggestions = [$"{detail.RealName}这个月出勤怎么样", $"{detail.RealName}最近课堂表现怎么样"]
        };
    }

    private async Task<AiToolResult> StudentAttendanceAsync(string? studentName, string? rangeText)
    {
        var (hit, candidates) = await ResolveStudentAsync(studentName);
        if (hit is null)
        {
            return UnresolvedStudent(studentName, candidates, "出勤");
        }

        if (!await _dataScope.CanAccessStudentAsync(hit.Id))
        {
            return Forbidden(hit.RealName);
        }

        var (from, to, label) = ParseRange(rangeText ?? "this_month", null, null);
        var stats = await attendance.GetStatisticsAsync(hit.Id, from, to);

        var one = stats.FirstOrDefault(x => x.StudentId == hit.Id);
        if (one is null || one.TotalCount == 0)
        {
            return new AiToolResult
            {
                Reply = $"{label}还没有 {hit.RealName} 的考勤记录。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = hit.RealName, Subtitle = label + "没有考勤记录" }]
            };
        }

        var reply = $"{hit.RealName}{label}出勤 {one.PresentCount}/{one.TotalCount} 次，出勤率 {Trim(one.AttendanceRate)}%。";
        if (one.AbsentCount > 0)
        {
            reply += $"缺勤 {one.AbsentCount} 次。";
        }
        else if (one.LateCount > 0)
        {
            reply += $"迟到 {one.LateCount} 次。";
        }

        return new AiToolResult
        {
            Reply = reply,
            Cards =
            [
                new AiCard
                {
                    Type = "metric",
                    Title = hit.RealName + " 出勤率",
                    Big = Trim(one.AttendanceRate),
                    BigUnit = "%",
                    Tone = one.AttendanceRate >= 90 ? "ok" : one.AttendanceRate >= 75 ? "warn" : "warn",
                    Subtitle = $"{label} · 共 {one.TotalCount} 次课"
                },
                new AiCard
                {
                    Type = "list",
                    Title = "明细",
                    Rows =
                    [
                        new() { Label = "出勤", Value = one.PresentCount + " 次", Tone = "ok" },
                        new() { Label = "迟到", Value = one.LateCount + " 次", Tone = one.LateCount > 0 ? "warn" : "mute" },
                        new() { Label = "请假", Value = one.LeaveCount + " 次", Tone = "mute" },
                        new() { Label = "缺勤", Value = one.AbsentCount + " 次", Tone = one.AbsentCount > 0 ? "warn" : "mute" }
                    ]
                }
            ],
            Suggestions = [$"{hit.RealName}还剩多少课时", $"{hit.RealName}的作业完成情况"]
        };
    }

    private async Task<AiToolResult> StudentHomeworkAsync(string? studentName)
    {
        var (hit, candidates) = await ResolveStudentAsync(studentName);
        if (hit is null)
        {
            return UnresolvedStudent(studentName, candidates, "作业");
        }

        if (!await _dataScope.CanAccessStudentAsync(hit.Id))
        {
            return Forbidden(hit.RealName);
        }

        var page = await students.GetHomeworkAsync(hit.Id, new PagedRequest { Page = 1, PageSize = 10 });
        if (page.Items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = $"{hit.RealName}还没有作业记录。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = hit.RealName, Subtitle = "没有作业记录" }]
            };
        }

        var done = page.Items.Count(x => x.Status >= 2);
        var card = new AiCard
        {
            Type = "list",
            Title = hit.RealName + " 的作业",
            Subtitle = $"最近 {page.Items.Count} 条 · 共 {page.Total} 条",
            Rows = page.Items.Take(8).Select(x => new AiCardRow
            {
                Label = x.Title,
                Value = HomeworkStatusText(x.Status),
                Hint = x.Time == default ? null : Local(x.Time).ToString("M月d日", CultureInfo.InvariantCulture),
                Tone = x.Status >= 2 ? "ok" : "warn"
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = $"{hit.RealName}最近 {page.Items.Count} 条作业里有 {done} 条已完成。",
            Cards = [card],
            Suggestions = [$"{hit.RealName}还剩多少课时", $"{hit.RealName}最近课堂表现怎么样"]
        };
    }

    private async Task<AiToolResult> StudentFeedbackAsync(string? studentName)
    {
        var (hit, candidates) = await ResolveStudentAsync(studentName);
        if (hit is null)
        {
            return UnresolvedStudent(studentName, candidates, "课堂反馈");
        }

        if (!await _dataScope.CanAccessStudentAsync(hit.Id))
        {
            return Forbidden(hit.RealName);
        }

        var page = await study.GetPagedAsync(new StudyQueryInput { StudentId = hit.Id, Page = 1, PageSize = 5 });
        if (page.Items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = $"{hit.RealName}还没有课堂反馈记录。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = hit.RealName, Subtitle = "还没有写过课堂反馈" }],
                Suggestions = ["我要写这节课的反馈"]
            };
        }

        var latest = page.Items[0];
        var avg = Math.Round(page.Items.Where(x => x.Rating > 0).Select(x => (double)x.Rating).DefaultIfEmpty(0).Average(), 1);

        var rows = new List<AiCardRow>();
        if (!string.IsNullOrWhiteSpace(latest.Performance))
        {
            rows.Add(new AiCardRow { Label = "表现", Value = latest.Performance!, Tone = "ok" });
        }

        if (!string.IsNullOrWhiteSpace(latest.Weakness))
        {
            rows.Add(new AiCardRow { Label = "薄弱点", Value = latest.Weakness!, Tone = "warn" });
        }

        if (!string.IsNullOrWhiteSpace(latest.NextPlan))
        {
            rows.Add(new AiCardRow { Label = "下一步", Value = latest.NextPlan! });
        }

        if (rows.Count == 0)
        {
            rows.Add(new AiCardRow { Label = "摘要", Value = latest.Summary ?? "（未填写）" });
        }

        return new AiToolResult
        {
            Reply = $"{hit.RealName}最近一次反馈（{Local(latest.CreatedTime):M月d日}）评分 {latest.Rating}/5，近 {page.Items.Count} 次平均 {avg}。",
            Cards =
            [
                new AiCard
                {
                    Type = "metric",
                    Title = hit.RealName + " 最近评分",
                    Big = latest.Rating.ToString(CultureInfo.InvariantCulture),
                    BigUnit = "/ 5",
                    Tone = latest.Rating >= 4 ? "ok" : latest.Rating >= 3 ? "warn" : "warn",
                    Subtitle = Local(latest.CreatedTime).ToString("M月d日 HH:mm", CultureInfo.InvariantCulture)
                },
                new AiCard { Type = "list", Title = "最近一次课堂反馈", Rows = rows }
            ],
            Suggestions = [$"{hit.RealName}还剩多少课时", "我要写这节课的反馈"]
        };
    }

    /* ───────────────────────── 家长 / 学生视角 ───────────────────────── */

    private async Task<AiToolResult> ParentChildrenAsync()
    {
        var children = await parents.GetMyChildrenAsync();

        if (children.Count == 0)
        {
            return new AiToolResult
            {
                Reply = "还没有绑定孩子。可以联系老师绑定后再看。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = "我的孩子", Subtitle = "尚未绑定" }]
            };
        }

        var total = children.Sum(x => x.RemainingHours);
        var rows = children.Select(x => new AiCardRow
        {
            Label = x.RealName,
            Value = Trim(x.RemainingHours) + " 课时",
            Hint = string.Join(" · ", new[] { x.Grade, x.Relation }.Where(s => !string.IsNullOrWhiteSpace(s))),
            Tone = x.RemainingHours <= 4 ? "warn" : "ok"
        }).ToList();

        var reply = children.Count == 1
            ? $"{children[0].RealName}还剩 {Trim(children[0].RemainingHours)} 课时。"
            : $"名下 {children.Count} 个孩子，合计还剩 {Trim(total)} 课时。";

        return new AiToolResult
        {
            Reply = reply,
            Cards =
            [
                new AiCard
                {
                    Type = children.Count == 1 ? "metric" : "list",
                    Title = children.Count == 1 ? children[0].RealName : "我的孩子",
                    Big = children.Count == 1 ? Trim(children[0].RemainingHours) : null,
                    BigUnit = children.Count == 1 ? "课时" : null,
                    Tone = children.Any(x => x.RemainingHours <= 4) ? "warn" : "ok",
                    Subtitle = children.Count == 1 ? "剩余课时" : null,
                    Rows = children.Count == 1 ? [] : rows
                }
            ],
            Suggestions = ["孩子这个月出勤怎么样", "孩子最近的作业完成情况"]
        };
    }

    private async Task<AiToolResult> MyDashboardAsync()
    {
        var dash = await statistics.GetStudentDashboardAsync();
        var next = dash.NextSchedule;

        var reply = $"你还剩 {Trim(dash.RemainingHours)} 课时";
        if (next is not null)
        {
            reply += $"，下一节课是 {Local(next.StartTime):M月d日 HH:mm} 的《{next.CourseName}》";
        }

        reply += dash.PendingHomeworkCount > 0 ? $"，还有 {dash.PendingHomeworkCount} 份作业没做。" : "，作业都完成了。";

        var result = new AiToolResult
        {
            Reply = reply,
            Suggestions = ["下一节课是什么时候", "我还有哪些作业没做", "这个月我出勤怎么样"]
        };

        result.Cards.Add(new AiCard
        {
            Type = "metric",
            Title = "剩余课时",
            Big = Trim(dash.RemainingHours),
            BigUnit = "课时",
            Tone = dash.RemainingHours <= 4 ? "warn" : "ok",
            Subtitle = next is null ? "暂无排课" : $"下一节 {Local(next.StartTime):M月d日 HH:mm} · {next.CourseName}",
            Rows = [new AiCardRow { Label = "待完成作业", Value = dash.PendingHomeworkCount + " 份", Tone = dash.PendingHomeworkCount > 0 ? "warn" : "mute" }]
        });

        if (dash.RecentSchedules.Count > 0)
        {
            result.Cards.Add(ScheduleListCard("最近的课", dash.RecentSchedules, 5));
        }

        return result;
    }

    /* ───────────────────────── 通用辅助 ───────────────────────── */

    /// <summary>角色归一：管理员合并为 TENANT_ADMIN，与 MenuCatalog 口径一致</summary>
    public string PrimaryRole()
    {
        if (CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            return AppConstants.Role.TenantAdmin;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            return AppConstants.Role.Teacher;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            return AppConstants.Role.Parent;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Student))
        {
            return AppConstants.Role.Student;
        }

        return string.Empty;
    }

    private async Task<List<ScheduleListDto>> LoadSchedulesAsync(
        DateTime fromLocal,
        DateTime toLocalExclusive,
        long? studentId = null)
    {
        var query = new ScheduleQueryInput
        {
            Page = 1,
            PageSize = 100,
            StudentId = studentId,
            From = AiClock.ToUtc(fromLocal),
            // ⚠️ 后端 To 是排他的（s.StartTime < query.To），所以传「结束日的次日 0 点」
            To = AiClock.ToUtc(toLocalExclusive)
        };

        var page = await schedule.GetPagedAsync(query);
        return page.Items;
    }

    private async Task<(StudentSimpleDto? Hit, List<string> Candidates)> ResolveStudentAsync(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || IsPronoun(raw))
        {
            // 没点名：学生就是本人，家长只有一个孩子时就是那个孩子。
            // 这一步让「我的作业」「孩子还剩多少课时」这类不带姓名的问法也能落地。
            //
            // 指代词走同一条路：「他/这孩子」的所指在上下文里，本地规则看不到上下文，
            // 但它至少不该被当成一个姓「那他」的人去查库 —— 那会得到
            // 「没找到叫『那他』的学生」，比老实反问难看得多。
            return (await DefaultStudentAsync(), []);
        }

        var keyword = raw.Trim();
        var all = await ResolvableStudentsAsync();

        var exact = all.FirstOrDefault(x => x.RealName == keyword);
        if (exact is not null)
        {
            return (exact, []);
        }

        var fuzzy = all
            .Where(x => x.RealName.Contains(keyword, StringComparison.Ordinal)
                        || keyword.Contains(x.RealName, StringComparison.Ordinal))
            .ToList();

        return fuzzy.Count == 1 ? (fuzzy[0], []) : (null, fuzzy.Take(5).Select(x => x.RealName).ToList());
    }

    /// <summary>指代对象在上下文里的词。命中就当「没点名」，交给默认学生或反问。</summary>
    private static readonly string[] PronounWords =
    [
        "他", "她", "它", "他们", "她们", "本人", "自己", "我", "你",
        "孩子", "这孩子", "那孩子", "这个孩子", "那个孩子", "我的孩子",
        "该学生", "这个学生", "那个学生", "该生", "这位学生", "那位学生"
    ];

    private static readonly string[] PronounPrefixes = ["那", "这", "就", "是", "给", "帮", "问"];

    /// <summary>
    /// 「那他」「这孩子」这类整体被当成姓名传进来的情况：剥掉口语前缀再判。
    /// 只在前缀剥完恰好等于指代词时才认定为指代，不会误伤「那英」这类真实姓名。
    /// </summary>
    private static bool IsPronoun(string raw)
    {
        var s = raw.Trim().Trim('的', '，', '。', '?', '？', '!', '！');

        foreach (var prefix in PronounPrefixes)
        {
            if (s.Length > prefix.Length && s.StartsWith(prefix, StringComparison.Ordinal))
            {
                s = s[prefix.Length..];
            }
        }

        return PronounWords.Contains(s);
    }

    /// <summary>
    /// 「按姓名找学生」的可搜索范围。
    ///
    /// <c>IStudentAppService.GetSimpleListAsync</c> 只对老师做了花名册过滤，
    /// 家长与学生拿到的是**整个租户**的学员 —— 若直接用它做姓名匹配，
    /// 家长随口输一个名字就能得到「有/没有这个人」的答案，甚至让候选列表泄出别人的孩子。
    /// 所以这里按角色把范围收死：家长只有自己的孩子，学生只有本人。
    /// 越权的第二道防线仍是 <see cref="IDataScopeService.CanAccessStudentAsync"/>。
    /// </summary>
    private async Task<List<StudentSimpleDto>> ResolvableStudentsAsync()
    {
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);

        if (!isAdmin && CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            var children = await parents.GetMyChildrenAsync();
            return children
                .Select(x => new StudentSimpleDto { Id = x.StudentId, RealName = x.RealName })
                .ToList();
        }

        if (!isAdmin && CurrentUser.StudentId.HasValue && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            var self = await DefaultStudentAsync();
            return self is null ? [] : [self];
        }

        return await students.GetSimpleListAsync(null);
    }

    /// <summary>当前账号唯一指向的学生（学生本人 / 只有一个孩子的家长），否则 null</summary>
    private async Task<StudentSimpleDto?> DefaultStudentAsync()
    {
        long? id = CurrentUser.StudentId;

        if (!id.HasValue && CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            var childIds = await _dataScope.GetMyChildIdsAsync();
            if (childIds.Count == 1)
            {
                id = childIds[0];
            }
        }

        if (!id.HasValue)
        {
            return null;
        }

        var entity = await _studentRepo.AsQueryable()
            .Where(x => x.Id == id.Value && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        return entity is null
            ? null
            : new StudentSimpleDto { Id = entity.Id, StudentNo = entity.StudentNo, RealName = entity.RealName };
    }

    /// <summary>
    /// 学生没解析出来时的三种文案。
    /// 文案必须按角色分：家长听到「告诉我学生姓名就行」会以为要自己去翻通讯录，
    /// 实际情况是他还没在机构那边绑定孩子 —— 该说清楚找谁办。
    /// </summary>
    private AiToolResult UnresolvedStudent(string? name, List<string> candidates, string what)
    {
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);

        // 指代词走到这里，说明本地规则（看不到上下文）认出了「他 / 这孩子 / 那他」，
        // 但当前角色又没有「默认学生」可以落 —— 老师就没有默认学生。
        // 此时该反问姓名，而不是把「那他」当成一个真人的名字去报「没找到叫『那他』的学生」：
        // 那句话既像在指责用户记错名字，又暴露了内部实现。
        if (!string.IsNullOrWhiteSpace(name) && IsPronoun(name))
        {
            name = null;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            if (!isAdmin && CurrentUser.IsInRole(AppConstants.Role.Parent))
            {
                return new AiToolResult
                {
                    Reply = "还没绑定孩子，眼下查不到具体学员的数据。请老师在「我的学员」里完成绑定，绑定后我就能查了。",
                    Empty = true,
                    Cards = [new AiCard { Type = "empty", Title = "我的孩子", Subtitle = "尚未绑定" }],
                    Suggestions = ["今天有什么安排"]
                };
            }

            return new AiToolResult
            {
                Reply = $"要查谁的{what}？告诉我学生姓名就行。",
                Empty = true,
                Suggestions = ["查一下今天有几节课"]
            };
        }

        if (candidates.Count > 0)
        {
            return new AiToolResult
            {
                Reply = $"「{name}」对应到多个学生：{string.Join("、", candidates)}。要查哪一个？",
                Empty = true,
                Suggestions = candidates.Take(3).Select(c => $"{c}还剩多少课时").ToList()
            };
        }

        var where = !isAdmin && CurrentUser.IsInRole(AppConstants.Role.Parent)
            ? "你绑定的孩子里"
            : "你的课程里";

        return new AiToolResult
        {
            Reply = $"没找到叫「{name}」的学生。可能是名字记差了，或者这个学生不在{where}。",
            Empty = true,
            Suggestions = ["今天有几节课"]
        };
    }

    private static AiToolResult Forbidden(string name) => new()
    {
        Reply = $"你没有权限查看 {name} 的数据。",
        Empty = true
    };

    private static AiToolResult Empty(string reply) => new()
    {
        Reply = reply,
        Empty = true
    };

    private static AiCard ScheduleListCard(string title, List<ScheduleListDto> items, int max)
    {
        var rows = items.Take(max).Select(x => new AiCardRow
        {
            Label = $"{Local(x.StartTime):M月d日 HH:mm}",
            Value = x.CourseName,
            Hint = string.Join(" · ", new[]
            {
                ScheduleStatusText(x.Status),
                x.Location,
                x.StudentCount > 0 ? $"{x.StudentCount} 人" : null
            }.Where(s => !string.IsNullOrWhiteSpace(s))),
            Tone = x.Status switch
            {
                (int)ScheduleStatus.Completed => "ok",
                (int)ScheduleStatus.InProgress => "brand",
                (int)ScheduleStatus.Leave => "warn",
                _ => "mute"
            }
        }).ToList();

        return new AiCard
        {
            Type = "list",
            Title = title,
            Subtitle = items.Count > max ? $"共 {items.Count} 节，这里显示前 {max} 节" : $"共 {items.Count} 节",
            Rows = rows
        };
    }

    private static string ScheduleStatusText(int status) => status switch
    {
        (int)ScheduleStatus.Scheduled => "待上课",
        (int)ScheduleStatus.InProgress => "进行中",
        (int)ScheduleStatus.Completed => "已完成",
        (int)ScheduleStatus.Cancelled => "已取消",
        (int)ScheduleStatus.Rescheduled => "已调课",
        (int)ScheduleStatus.Leave => "已请假",
        _ => "未知"
    };

    private static string HomeworkStatusText(int status) => status switch
    {
        0 => "待提交",
        1 => "待提交",
        2 => "已提交",
        3 => "已批改",
        _ => "进行中"
    };

    private static string? Get(Dictionary<string, string> args, string key)
        => args.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    /// <summary>去掉多余的小数：12.50 → 12.5，12.00 → 12</summary>
    private static string Trim(decimal value)
        => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static DateTime Local(DateTime utc)
        => AiClock.ToLocal(utc);

    private static string DateLabel(DateTime localDay)
    {
        var today = AiClock.LocalToday;
        var diff = (localDay.Date - today).Days;
        return diff switch
        {
            0 => "今天",
            1 => "明天",
            2 => "后天",
            -1 => "昨天",
            _ => localDay.ToString("M月d日", CultureInfo.InvariantCulture)
        };
    }

    private static DateTime? ParseDay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = text.Trim();
        var today = AiClock.LocalToday;

        if (s.Contains("今天", StringComparison.Ordinal) || s.Equals("today", StringComparison.OrdinalIgnoreCase))
        {
            return today;
        }

        if (s.Contains("明天", StringComparison.Ordinal) || s.Equals("tomorrow", StringComparison.OrdinalIgnoreCase))
        {
            return today.AddDays(1);
        }

        if (s.Contains("后天", StringComparison.Ordinal))
        {
            return today.AddDays(2);
        }

        if (s.Contains("昨天", StringComparison.Ordinal) || s.Equals("yesterday", StringComparison.OrdinalIgnoreCase))
        {
            return today.AddDays(-1);
        }

        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.Date;
        }

        return null;
    }

    /// <summary>
    /// 解析时间范围，返回「本地起始日 0 点」「本地结束日次日 0 点（排他）」「中文标签」。
    /// 语义与小程序「全部课程」页一致：近一周 = 今天往前一周，不是往后。
    ///
    /// ═══ 为什么认不出来的范围不能再落到「这个月」（2026-10-25 实测）═══
    /// 模型会把用户嘴里的「周末」写成 <c>range=this_weekend</c> —— 它照着参数说明的格式
    /// 自己造了个值，而旧实现所有认不出的键都掉进 <c>default</c>，也就是**整整一个月**。
    /// 于是「这周末有几节课」答出「这个月共 15 节课」：数字是真的，范围是错的，
    /// 而回显里那行 <c>时间 this_weekend</c> 还让用户以为它听懂了。
    ///
    /// 现在做两件事：① 把「周末」真正实现（它是最常被问、也最容易被造出来的那个值）；
    /// ② 仍然认不出的键**回落到调用方给的本职默认**（课表默认这周、课时默认这个月），
    /// 不再一律当月 —— 范围错了要错得近，不能跨一个数量级。
    /// </summary>
    internal static (DateTime From, DateTime ToExclusive, string Label) ParseRange(
        string? range,
        string? fromText,
        string? toText,
        string fallback = "this_month")
    {
        var today = AiClock.LocalToday;
        var key = (range ?? string.Empty).Trim().ToLowerInvariant();

        if (DateTime.TryParse(fromText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fromParsed))
        {
            var start = fromParsed.Date;
            var end = DateTime.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var toParsed)
                ? toParsed.Date
                : start;

            return (start, end.AddDays(1), $"{start:M月d日}—{end:M月d日}");
        }

        switch (key)
        {
            // 周末 = 本周六 0 点 → 下周一 0 点（周日晚也算在内）。
            // 用「周六..周一」这种左闭右开表达，比「周六..周日」少一次 +1 的边界心算。
            case "this_weekend" or "weekend" or "这个周末" or "本周末" or "周末":
            {
                var saturday = StartOfWeek(today).AddDays(5);
                return (saturday, saturday.AddDays(2), "这个周末");
            }

            case "next_weekend" or "下个周末" or "下周末":
            {
                var saturday = StartOfWeek(today).AddDays(12);
                return (saturday, saturday.AddDays(2), "下个周末");
            }

            case "last_weekend" or "上个周末" or "上周末":
            {
                var saturday = StartOfWeek(today).AddDays(-2);
                return (saturday, saturday.AddDays(2), "上个周末");
            }

            case "next_week" or "下周":
            {
                var monday = StartOfWeek(today).AddDays(7);
                return (monday, monday.AddDays(7), "下周");
            }

            // 闭集里没有的Range，模型只能硬套一个最像的 —— 「下下周」实测被压成 next_week，
            // 于是问再下一周答下周：数字全真、整整错开 7 天，而回显看不出错。
            // 补进词表才是根治，靠提示词叮嘱模型「别硬套」治不了。
            case "week_after_next" or "下下周" or "下下个星期" or "大下周":
            {
                var monday = StartOfWeek(today).AddDays(14);
                return (monday, monday.AddDays(7), "下下周");
            }

            case "week_before_last" or "上上周" or "上上个星期" or "大上周":
            {
                var monday = StartOfWeek(today).AddDays(-14);
                return (monday, monday.AddDays(7), "上上周");
            }

            case "last_week" or "上周":
            {
                var monday = StartOfWeek(today).AddDays(-7);
                return (monday, monday.AddDays(7), "上周");
            }

            case "this_week" or "本周" or "这周":
            {
                var monday = StartOfWeek(today);
                return (monday, monday.AddDays(7), "这周");
            }

            case "next_month" or "下个月":
            {
                var first = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
                return (first, first.AddMonths(1), "下个月");
            }

            case "last_month" or "上个月":
            {
                var first = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(-1);
                return (first, first.AddMonths(1), "上个月");
            }

            case "30d" or "30天" or "近30天":
                return (today.AddDays(-29), today.AddDays(1), "近 30 天");

            case "7d" or "7天" or "近7天" or "近一周":
                return (today.AddDays(-6), today.AddDays(1), "近 7 天");

            case "yesterday" or "昨天":
                return (today.AddDays(-1), today, "昨天");

            case "tomorrow" or "明天":
                return (today.AddDays(1), today.AddDays(2), "明天");

            case "today" or "今天":
                return (today, today.AddDays(1), "今天");

            case "this_month" or "本月" or "这个月":
            {
                var first = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);
                return (first, first.AddMonths(1), "这个月");
            }

            // 认不出来的键：回落到调用方本职的默认范围。
            // 加 fallback == key 的判断是防呆 —— 万一哪天有人把默认值写成同一个造出来的键，
            // 递归就停不下来了；宁可当月。
            default:
            {
                var safe = string.IsNullOrWhiteSpace(fallback) || fallback.Trim().ToLowerInvariant() == key
                    ? "this_month"
                    : fallback;

                return ParseRange(safe, null, null);
            }
        }
    }

    private static DateTime StartOfWeek(DateTime day)
    {
        var offset = ((int)day.DayOfWeek + 6) % 7;  // 周一为一周起点
        return day.Date.AddDays(-offset);
    }
}

/// <summary>
/// 本地时区时钟。后端全 UTC，用户说「今天」按中国标准时间解释。
/// </summary>
public static class AiClock
{
    private static readonly TimeZoneInfo Tz = Resolve();

    public static DateTime LocalToday
    {
        get
        {
            var now = ToLocal(DateTime.UtcNow);
            return new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Unspecified);
        }
    }

    public static DateTime ToLocal(DateTime utc)
        => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Tz);

    public static DateTime ToUtc(DateTime local)
        => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Tz);

    private static TimeZoneInfo Resolve()
    {
        foreach (var id in new[] { "Asia/Shanghai", "China Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
                // 换下一个
            }
            catch (InvalidTimeZoneException)
            {
                // 换下一个
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("ChinaStandard", TimeSpan.FromHours(8), "China Standard", "China Standard");
    }
}
