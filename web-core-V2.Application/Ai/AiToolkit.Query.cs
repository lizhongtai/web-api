using System.Globalization;
using web_core_V2.Application.Homeworks;
using web_core_V2.Application.Schedules;
using web_core_V2.Application.Students;
using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Application.Ai;

/// <summary>
/// 语义查询上下文：**实体 + 指标 + 过滤 + 分组 + 排序**。
///
/// 为什么不给每种问法配一个工具：
/// 工具的数量会随「问法」增长，而问法是无限的 —— 「谁课时最少」「每门课各几节」
/// 「作业提交率」各来一个，半年后就是几十个近似工具，`switch` 也就跟着长。
/// 这里把能力拆成两维：实体（有限、稳定的业务对象）× 指标（有限的计算方式），
/// 组合出来的问法由同一段执行逻辑覆盖。**新增问法不需要改代码**，
/// 判据很简单：加一个新问法时要不要动文件。
///
/// 约束：
///   · 实体只有三个 —— 学员（student）、课次（schedule）、作业（homework）；
///   · 只读，全部复用既有 Service 的 Get*；
///   · 权限不在这里判，仍由 <see cref="ResolvableStudentsAsync"/> /
///     <see cref="CanAccessStudentAsync"/> 这条既有防线负责。
/// </summary>
public sealed class AiQueryContext
{
    public string Entity { get; init; } = "student";

    public string Metric { get; init; } = "list";

    public string? Group { get; init; }

    public string? Order { get; init; }

    public string? Range { get; init; }

    public string? From { get; init; }

    public string? To { get; init; }

    public string? Student { get; init; }

    public string? Course { get; init; }

    public string? Status { get; init; }

    public int Limit { get; init; } = 10;

    /// <summary>
    /// 模型照用户的话造出来、但词表里没有的条件（形如 <c>order=attendance_desc</c>）。
    ///
    /// 每一项都会被静默落回默认值 —— 数字全是真的，问的那件事却被换掉了，
    /// 而这正是用户自己看不出来的那种答非所问。留着它，是为了在答案里点名说一句。
    /// </summary>
    public List<string> Dropped { get; init; } = [];

    /* ── 词表 ──
       小模型（glm-4-flash）经常把枚举值写成中文，而中文又是更好的提示词写法。
       两套都收，别让「换个说法就查不了」成为新的答非所问。 */

    private static readonly Dictionary<string, string> Entities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["student"] = "student", ["学员"] = "student", ["学生"] = "student",
        ["花名册"] = "student", ["学生名单"] = "student", ["人"] = "student",
        ["schedule"] = "schedule", ["课次"] = "schedule", ["排课"] = "schedule",
        ["课表"] = "schedule", ["上课"] = "schedule", ["课程安排"] = "schedule",
        ["homework"] = "homework", ["作业"] = "homework"
    };

    private static readonly Dictionary<string, string> Metrics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["count"] = "count", ["数量"] = "count", ["个数"] = "count",
        ["几个"] = "count", ["多少"] = "count", ["人数"] = "count", ["几节"] = "count",
        ["list"] = "list", ["清单"] = "list", ["列表"] = "list",
        ["名单"] = "list", ["都有谁"] = "list", ["明细"] = "list",
        ["sum"] = "sum", ["合计"] = "sum", ["总和"] = "sum", ["一共"] = "sum", ["总计"] = "sum",
        ["avg"] = "avg", ["平均"] = "avg", ["均值"] = "avg",
        ["rate"] = "rate", ["完成率"] = "rate", ["提交率"] = "rate", ["比例"] = "rate"
    };

    private static readonly Dictionary<string, string> Groups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["course"] = "course", ["课程"] = "course", ["按课程"] = "course",
        ["grade"] = "grade", ["年级"] = "grade", ["按年级"] = "grade",
        ["day"] = "day", ["天"] = "day", ["每天"] = "day", ["按天"] = "day",
        ["status"] = "status", ["状态"] = "status", ["按状态"] = "status"
    };

    private static readonly Dictionary<string, string> Orders = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hours_asc"] = "hours_asc", ["课时升序"] = "hours_asc",
        ["最少"] = "hours_asc", ["从少到多"] = "hours_asc", ["升序"] = "hours_asc",
        ["hours_desc"] = "hours_desc", ["课时降序"] = "hours_desc",
        ["最多"] = "hours_desc", ["从多到少"] = "hours_desc", ["降序"] = "hours_desc",
        ["value_desc"] = "value_desc", ["value_asc"] = "value_asc",
        ["time_asc"] = "time_asc", ["时间正序"] = "time_asc",
        ["time_desc"] = "time_desc", ["时间倒序"] = "time_desc", ["最近"] = "time_desc"
    };

    public static AiQueryContext FromArgs(Dictionary<string, string> args)
    {
        var dropped = new List<string>();

        var entity = Pick(args, "entity", Entities, "student", dropped);
        var metric = Pick(args, "metric", Metrics, "list", dropped);
        var group = Pick(args, "group", Groups, null, dropped);
        var order = Pick(args, "order", Orders, null, dropped);

        // 分组本身就决定了「按什么排」，不必再让模型多填一次
        if (group is not null && order is null)
        {
            order = group == "grade" || group == "course" ? "value_desc" : "time_asc";
        }

        int.TryParse(Read(args, "limit"), out var limit);

        return new AiQueryContext
        {
            Entity = entity,
            Metric = metric,
            Group = group,
            Order = order,
            Dropped = dropped,
            Range = Read(args, "range"),
            From = Read(args, "from"),
            To = Read(args, "to"),
            Student = Read(args, "student"),
            Course = Read(args, "course"),
            Status = Read(args, "status"),
            Limit = limit is > 0 and <= 50 ? limit : 10
        };
    }

    /// <summary>
    /// 中文与英文两套词表都认；认不出就落回默认值，不报错，并把原话记进 <c>dropped</c>。
    ///
    /// 落回默认是必要的（模型会照用户的话生造 order=attendance_desc 这种值），
    /// 但**默默**落回就等于换了个问题回答 —— 记下来才可能在答案里说一句。
    /// </summary>
    private static string? Pick(
        Dictionary<string, string> args,
        string key,
        Dictionary<string, string> table,
        string? fallback,
        List<string> dropped)
    {
        var raw = Read(args, key);
        if (raw is null)
        {
            return fallback;
        }

        if (table.TryGetValue(raw, out var code))
        {
            return code;
        }

        dropped.Add($"{key}={raw}");
        return fallback;
    }

    private static string? Read(Dictionary<string, string> args, string key)
        => args.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
}

public sealed partial class AiToolkit
{
    /* ───────────────────────── 入口 ───────────────────────── */

    /// <summary>
    /// 组合查询。实体三选一，指标按实体能力降级 —— 问了一个该实体不支持的指标时
    /// 退回清单，而不是答「查不了」：用户要的东西清单里通常也有。
    /// </summary>
    private async Task<AiToolResult> QueryAsync(Dictionary<string, string> args)
    {
        var q = AiQueryContext.FromArgs(args);

        var result = EntityHandlers.TryGetValue(q.Entity, out var handler)
            ? await handler(this, q)
            : Empty("我能按「学员 / 课次 / 作业」三类来查。你想看哪一类？");

        // 实测「谁这周出勤最差」→ 模型给 order=attendance_desc（词表里没有）→ 落回按课时排，
        // 于是它一本正经地答「最少的是李四（0 课时）」：数字对、人也在，问的维度被换掉了。
        // 这种替换用户自己看不出来，只能在答案里点名 —— 宁可承认少算了一维。
        if (q.Dropped.Count > 0 && !result.Empty)
        {
            logger.LogInformation("[AI-QUERY] 落回默认的条件：{Dropped}（entity={Entity} metric={Metric}）",
                string.Join("、", q.Dropped), q.Entity, q.Metric);

            result.Reply = $"这句话里有个条件我这边算不了（{Describe(q.Dropped)}），" +
                           $"下面是去掉它之后的结果，你要的维度请到对应列表页看。\n{result.Reply}";
        }

        return result;
    }

    /// <summary>把 order=xxx 这种内部写法翻成一句人话（用户不该在回复里看到枚举名）</summary>
    private static string Describe(List<string> dropped)
    {
        var labels = dropped.Select(d =>
        {
            var key = d.Split('=', 2)[0];
            return key switch
            {
                "order" => "这个排序方式",
                "group" => "这种分组",
                "entity" => "这类数据",
                "metric" => "这个统计口径",
                _ => key
            };
        }).Distinct();

        return string.Join("、", labels);
    }

    /// <summary>
    /// 实体 → 执行器。
    ///
    /// 条目数等于**实体数**，不随问法增长 —— 这是它和 `switch (toolName)` 的本质区别。
    /// 加实体是业务扩张（真需要新数据源），加问法只是换 args。
    /// </summary>
    private static readonly Dictionary<string, Func<AiToolkit, AiQueryContext, Task<AiToolResult>>> EntityHandlers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["student"] = static (t, q) => t.QueryStudentAsync(q),
            ["schedule"] = static (t, q) => t.QueryScheduleAsync(q),
            ["homework"] = static (t, q) => t.QueryHomeworkAsync(q)
        };

    /* ───────────────────────── 学员 ───────────────────────── */

    private sealed record StudentRow(long Id, string Name, string? No, string? Grade, decimal Hours);

    /// <summary>
    /// 当前账号看得见的学员及其剩余课时。
    /// 家长只有孩子、学生只有本人 —— 与 <see cref="ResolvableStudentsAsync"/> 同一套边界。
    /// </summary>
    private async Task<List<StudentRow>> LoadStudentRowsAsync()
    {
        // 学生本人 / 只有一个孩子的家长：只可能有一条
        var self = await DefaultStudentAsync();
        if (self is not null && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            var detail = await students.GetAsync(self.Id);
            return
            [
                new StudentRow(detail.Id, detail.RealName, detail.StudentNo,
                    detail.Grade, detail.Courses.Sum(x => x.RemainingHours))
            ];
        }

        if (!CurrentUser.IsSuperAdmin && CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            var children = await parents.GetMyChildrenAsync();
            return children
                .Select(x => new StudentRow(x.StudentId, x.RealName, null, x.Grade, x.RemainingHours))
                .ToList();
        }

        var page = await students.GetPagedAsync(new StudentQueryInput { Page = 1, PageSize = 200 });

        return page.Items
            .Select(x => new StudentRow(x.Id, x.RealName, x.StudentNo, x.Grade, x.RemainingHours ?? 0))
            .ToList();
    }

    private async Task<AiToolResult> QueryStudentAsync(AiQueryContext q)
    {
        var rows = await LoadStudentRowsAsync();

        if (rows.Count == 0)
        {
            return new AiToolResult
            {
                Reply = "你的花名册上还没有学员。",
                Empty = true,
                Interpretation = "学员 · 全部",
                Cards = [new AiCard { Type = "empty", Title = "我的学员", Subtitle = "还没有绑定学员" }],
                Suggestions = ["今天有几节课"]
            };
        }

        var scope = new List<string>();

        if (!string.IsNullOrWhiteSpace(q.Student))
        {
            var (hit, candidates) = await ResolveStudentAsync(q.Student);

            if (hit is null)
            {
                return UnresolvedStudent(q.Student, candidates, "课时");
            }

            rows = rows.Where(x => x.Id == hit.Id).ToList();
            scope.Add($"学员 {hit.RealName}");
        }

        // 按课程筛学员要逐个学员查在读课程（N 次查询），卡片上也不好看 ——
        // 宁可说清楚去哪看，也不要为了「看起来全能」去猜。
        if (!string.IsNullOrWhiteSpace(q.Course))
        {
            return Empty($"按课程筛学员得去学员列表页按「{q.Course}」过滤，我这边只能按姓名和年级筛。");
        }

        if (q.Group == "grade")
        {
            return StudentByGrade(rows, q);
        }

        if (q.Group is not null)
        {
            return Empty("学员只能按年级分组。想看每门课几个人，用「课程清单」。");
        }

        var orderText = "课时少→多";

        rows = (q.Order switch
        {
            "hours_desc" => rows.OrderByDescending(x => x.Hours).ToList(),
            "value_desc" => rows.OrderByDescending(x => x.Hours).ToList(),
            "time_asc" or "time_desc" => rows.OrderBy(x => x.Name, StringComparer.Ordinal).ToList(),
            _ => rows.OrderBy(x => x.Hours).ToList()
        });

        if (q.Order is null or "hours_asc")
        {
            orderText = "课时少→多";
        }
        else if (q.Order is "hours_desc" or "value_desc")
        {
            orderText = "课时多→少";
        }
        else
        {
            orderText = "按姓名";
        }

        var totalHours = rows.Sum(x => x.Hours);
        var who = scope.Count > 0 ? "该学员" : "你的学员";
        var isList = q.Metric is not ("count" or "sum" or "avg");

        // 指标本身要进回显：只写「学员 · 全部」看不出问的是人数、合计还是平均。
        // 排序则相反 —— 汇总类跟排序无关，别把「课时少→多」写在合计结果旁边。
        var metricLabel = q.Metric switch
        {
            "count" => "人数",
            "sum" => "课时合计",
            "avg" => "人均课时",
            _ => (string?)null
        };

        var interpretation = string.Join(" · ", new[]
            {
                "学员",
                metricLabel,
                scope.Count > 0 ? scope[0] : "全部",
                isList ? orderText : null
            }
            .Where(s => !string.IsNullOrWhiteSpace(s)));

        switch (q.Metric)
        {
            case "count":
                return MetricCard(
                    rows.Count.ToString(CultureInfo.InvariantCulture), "人",
                    "学员人数", $"{who}共 {rows.Count} 人。", interpretation,
                    ["谁剩下的课时最少", "我带了哪些课"]);

            case "sum":
                return MetricCard(
                    Trim(totalHours), "课时",
                    "剩余课时合计",
                    $"{who}合计还剩 {Trim(totalHours)} 课时（{rows.Count} 人）。",
                    interpretation, ["平均每人剩多少课时", "谁剩下的课时最少"]);

            case "avg":
            {
                var avg = Math.Round(totalHours / rows.Count, 1);
                return MetricCard(
                    Trim(avg), "课时",
                    "人均剩余",
                    $"{who}平均每人剩 {Trim(avg)} 课时（{rows.Count} 人，合计 {Trim(totalHours)}）。",
                    interpretation, ["谁剩下的课时最少", "这周课表给我看看"]);
            }
        }

        var low = rows.Where(x => x.Hours <= 4).ToList();

        // 文案必须跟着排序走：早期这里写死「按剩余课时从少到多排」，
        // 用户问「谁课时最多」时会看到一句和数据相反的解释 —— 解释错了比不解释更糟。
        var reply = $"{who}共 {rows.Count} 人，" + (orderText switch
        {
            "课时少→多" => $"最少的是 {rows[0].Name}（{Trim(rows[0].Hours)} 课时）",
            "课时多→少" => $"最多的是 {rows[0].Name}（{Trim(rows[0].Hours)} 课时）",
            _ => "名单按姓名排列"
        }) + "。";

        if (low.Count > 0 && orderText != "按姓名")
        {
            reply += $"其中 {low.Count} 人只剩 4 课时及以下。";
        }

        var card = new AiCard
        {
            Type = "list",
            Title = scope.Count > 0 ? scope[0] : "我的学员",
            Subtitle = $"共 {rows.Count} 人 · {orderText}",
            Rows = rows.Take(q.Limit).Select(x => new AiCardRow
            {
                Label = x.Name,
                Value = Trim(x.Hours) + " 课时",
                Hint = string.Join(" · ", new[] { x.Grade, x.No }.Where(s => !string.IsNullOrWhiteSpace(s))),
                Tone = x.Hours <= 4 ? "warn" : "ok"
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = reply,
            Cards = [card],
            Interpretation = interpretation,
            Suggestions = ["谁剩下的课时最少", "这周每门课各几节"]
        };
    }

    private static AiToolResult StudentByGrade(List<StudentRow> rows, AiQueryContext q)
    {
        var byHours = q.Metric == "sum";

        var groups = rows
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Grade) ? "未填年级" : x.Grade!)
            .Select(g => (Label: g.Key, Count: g.Count(), Hours: g.Sum(x => x.Hours)))
            .OrderByDescending(x => byHours ? x.Hours : x.Count)
            .ToList();

        var card = new AiCard
        {
            Type = "list",
            Title = "按年级",
            Subtitle = $"共 {rows.Count} 人",
            Rows = groups.Select(x => new AiCardRow
            {
                Label = x.Label,
                Value = byHours ? Trim(x.Hours) + " 课时" : x.Count + " 人"
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = byHours
                ? $"你的 {rows.Count} 名学生按年级的课时合计如上，最多的是{groups[0].Label}。"
                : $"你的 {rows.Count} 名学生分布在 {groups.Count} 个年级，{groups[0].Label}人数最多。",
            Cards = [card],
            Interpretation = byHours ? "学员 · 按年级分组 · 课时合计" : "学员 · 按年级分组 · 人数",
            Suggestions = ["谁剩下的课时最少", "我带了哪些课"]
        };
    }

    /* ───────────────────────── 课次 ───────────────────────── */

    private async Task<AiToolResult> QueryScheduleAsync(AiQueryContext q)
    {
        long? studentId = null;
        var scope = new List<string>();

        if (!string.IsNullOrWhiteSpace(q.Student))
        {
            var (hit, candidates) = await ResolveStudentAsync(q.Student);

            if (hit is null)
            {
                return UnresolvedStudent(q.Student, candidates, "课次");
            }

            studentId = hit.Id;
            scope.Add($"学员 {hit.RealName}");
        }

        // 第四个参数是「认不出的 range 时按什么算」：query 的 range 默认 this_week，
        // 与工具参数说明一致；不能让它掉进 this_month（数字差一个数量级，用户看不出来）。
        var (from, to, rangeLabel) = ParseRange(q.Range ?? "this_week", q.From, q.To, "this_week");
        var items = await LoadSchedulesAsync(from, to, studentId);
        scope.Insert(0, rangeLabel);

        if (!string.IsNullOrWhiteSpace(q.Course))
        {
            var course = q.Course.Trim();
            items = items.Where(x => x.CourseName.Contains(course, StringComparison.Ordinal)).ToList();
            scope.Add($"课程 {course}");
        }

        if (!string.IsNullOrWhiteSpace(q.Status))
        {
            var status = q.Status.Trim();
            items = items.Where(x => int.TryParse(status, out var code)
                    ? x.Status == code
                    : ScheduleStatusText(x.Status).Contains(status, StringComparison.Ordinal))
                .ToList();
            scope.Add($"状态 {status}");
        }

        var interpretation = string.Join(" · ", new[] { "课次" }.Concat(scope)
            .Concat(new[] { q.Group switch { "course" => "按课程分组", "day" => "按天分组", "status" => "按状态分组", _ => null } })
            .Where(s => !string.IsNullOrWhiteSpace(s)));

        if (q.Group is "course" or "day" or "status")
        {
            return ScheduleGrouped(items, q, scope[0], interpretation);
        }

        if (items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = $"{string.Join(" · ", scope)}没有排课。",
                Empty = true,
                Cards = [new AiCard { Type = "empty", Title = scope[0], Subtitle = "这个范围里没有课次" }],
                Interpretation = interpretation,
                Suggestions = ["看一下今天的课", "这周课表给我看看"]
            };
        }

        if (q.Metric == "count")
        {
            var days = items.GroupBy(x => Local(x.StartTime).Date).Count();
            return MetricCard(
                items.Count.ToString(CultureInfo.InvariantCulture), "节",
                $"{scope[0]}课次",
                $"{string.Join(" · ", scope)}共 {items.Count} 节课，分布在 {days} 天。",
                interpretation, ["这周每门课各几节", "今天的课怎么排的"]);
        }

        var first = items[0];
        var byDay = items.GroupBy(x => Local(x.StartTime).Date).Count();

        return new AiToolResult
        {
            Reply = $"{string.Join(" · ", scope)}共 {items.Count} 节课，分布在 {byDay} 天，最早一节是 {Local(first.StartTime):M月d日 HH:mm} 的《{first.CourseName}》。",
            Cards = [ScheduleListCard(string.Join(" ", scope) + "的课", items, q.Limit)],
            Interpretation = interpretation,
            Suggestions = ["这周每门课各几节", "有哪些作业还没批"]
        };
    }

    private AiToolResult ScheduleGrouped(List<ScheduleListDto> items, AiQueryContext q, string rangeLabel, string interpretation)
    {
        if (items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = $"{rangeLabel}没有排课。",
                Empty = true,
                Interpretation = interpretation,
                Cards = [new AiCard { Type = "empty", Title = rangeLabel, Subtitle = "这个范围里没有课次" }]
            };
        }

        var byCourse = q.Group == "course";

        var groups = q.Group switch
        {
            "course" => items.GroupBy(x => x.CourseName)
                .Select(g => (Label: g.Key, Count: g.Count())),
            "day" => items.GroupBy(x => Local(x.StartTime).ToString("M月d日", CultureInfo.InvariantCulture))
                .Select(g => (Label: g.Key, Count: g.Count())),
            _ => items.GroupBy(x => ScheduleStatusText(x.Status))
                .Select(g => (Label: g.Key, Count: g.Count()))
        };

        var ordered = groups
            .OrderByDescending(x => x.Count)
            .ToList();

        var title = q.Group switch
        {
            "course" => "按课程",
            "day" => "按天",
            _ => "按状态"
        };

        var card = new AiCard
        {
            Type = "list",
            Title = $"{rangeLabel}{title}",
            Subtitle = $"共 {items.Count} 节",
            Rows = ordered.Take(q.Limit).Select(x => new AiCardRow
            {
                Label = x.Label,
                Value = $"{x.Count} 节",
                Tone = "brand"
            }).ToList()
        };

        var reply = byCourse
            ? $"{rangeLabel}共 {items.Count} 节课，分布在 {ordered.Count} 门课，{ordered[0].Label}最多（{ordered[0].Count} 节）。"
            : $"{rangeLabel}共 {items.Count} 节课，按{title[1..]}看如图，{ordered[0].Label}最多（{ordered[0].Count} 节）。";

        return new AiToolResult
        {
            Reply = reply,
            Cards = [card],
            Interpretation = interpretation,
            Suggestions = ["今天有几节课", "有哪些作业还没批"]
        };
    }

    /* ───────────────────────── 作业 ───────────────────────── */

    private async Task<AiToolResult> QueryHomeworkAsync(AiQueryContext q)
    {
        var scope = new List<string>();
        long? studentId = null;

        if (!string.IsNullOrWhiteSpace(q.Student))
        {
            var (hit, candidates) = await ResolveStudentAsync(q.Student);

            if (hit is null)
            {
                return UnresolvedStudent(q.Student, candidates, "作业");
            }

            studentId = hit.Id;
            scope.Add($"学员 {hit.RealName}");
        }

        var page = await homework.GetPagedAsync(new HomeworkQueryInput
        {
            Page = 1,
            PageSize = 100,
            StudentId = studentId
        });

        var items = page.Items.ToList();

        if (!string.IsNullOrWhiteSpace(q.Course))
        {
            var course = q.Course.Trim();
            items = items.Where(x => x.CourseName.Contains(course, StringComparison.Ordinal)).ToList();
            scope.Add($"课程 {course}");
        }

        if (!string.IsNullOrWhiteSpace(q.Status))
        {
            var status = q.Status.Trim();
            items = IsUnsubmitted(status)
                ? items.Where(x => x.SubmittedCount == 0).ToList()
                : items.Where(x => x.SubmittedCount > 0).ToList();
            scope.Add(IsUnsubmitted(status) ? "还没人交" : "已有人提交");
        }

        var metricLabel = q.Metric switch
        {
            "count" => "份数",
            "rate" => "提交率",
            _ => (string?)null
        };

        var interpretation = string.Join(" · ", new[] { "作业", metricLabel }.Concat(scope)
            .Concat(new[] { q.Group switch { "course" => "按课程分组", "status" => "按状态分组", _ => null } })
            .Where(s => !string.IsNullOrWhiteSpace(s)));

        if (items.Count == 0)
        {
            return new AiToolResult
            {
                Reply = "没有符合条件的作业。",
                Empty = true,
                Interpretation = interpretation,
                Cards = [new AiCard { Type = "empty", Title = "作业", Subtitle = "这个条件下没有作业" }],
                Suggestions = ["有哪些作业还没批", "我要布置作业"]
            };
        }

        if (q.Group is "course" or "status")
        {
            return HomeworkGrouped(items, q, interpretation);
        }

        var students = items.Sum(x => x.StudentCount);
        var submitted = items.Sum(x => x.SubmittedCount);
        var rate = students > 0 ? Math.Round(submitted * 100d / students, 1) : 0;

        switch (q.Metric)
        {
            case "count":
                return MetricCard(
                    items.Count.ToString(CultureInfo.InvariantCulture), "份",
                    "作业份数", $"符合条件的作业有 {items.Count} 份，应交 {students} 人次、已交 {submitted} 人次。",
                    interpretation, ["哪些作业还没人交", "作业提交率是多少"]);

            case "rate":
                return MetricCard(
                    Trim((decimal)rate), "%",
                    "作业提交率",
                    $"{items.Count} 份作业整体提交率 {rate}%（已交 {submitted} / 应交 {students} 人次）。",
                    interpretation, ["哪些作业还没人交", "有哪些作业还没批"]);
        }

        var card = new AiCard
        {
            Type = "list",
            Title = "作业",
            Subtitle = $"共 {items.Count} 份 · 整体提交率 {rate}%",
            Rows = items.Take(q.Limit).Select(x => new AiCardRow
            {
                Label = x.Title,
                Value = $"{x.SubmittedCount}/{x.StudentCount}",
                Hint = x.Deadline is null ? x.CourseName : $"{x.CourseName} · {Local(x.Deadline.Value):M月d日} 截止",
                Tone = x.SubmittedCount >= x.StudentCount && x.StudentCount > 0 ? "ok" : "mute"
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = $"{string.Join("、", scope.Count > 0 ? scope : new List<string> { "作业" })}共 {items.Count} 份，整体提交率 {rate}%。",
            Cards = [card],
            Interpretation = interpretation,
            Suggestions = ["哪些作业还没人交", "有哪些作业还没批"]
        };
    }

    private AiToolResult HomeworkGrouped(List<HomeworkListDto> items, AiQueryContext q, string interpretation)
    {
        var groups = (q.Group == "course"
                ? items.GroupBy(x => x.CourseName).Select(g => (Label: g.Key, Count: g.Count(), Submitted: g.Sum(x => x.SubmittedCount), Students: g.Sum(x => x.StudentCount)))
                : items.GroupBy(x => x.SubmittedCount > 0 ? "已有人提交" : "还没人交").Select(g => (Label: g.Key, Count: g.Count(), Submitted: g.Sum(x => x.SubmittedCount), Students: g.Sum(x => x.StudentCount))))
            .OrderByDescending(x => x.Count)
            .ToList();

        var card = new AiCard
        {
            Type = "list",
            Title = q.Group == "course" ? "按课程" : "按提交情况",
            Subtitle = $"共 {items.Count} 份",
            Rows = groups.Take(q.Limit).Select(x => new AiCardRow
            {
                Label = x.Label,
                Value = $"{x.Count} 份",
                Hint = x.Students > 0 ? $"提交率 {Math.Round(x.Submitted * 100d / x.Students, 1)}%" : null,
                Tone = "brand"
            }).ToList()
        };

        return new AiToolResult
        {
            Reply = q.Group == "course"
                ? $"作业分布在 {groups.Count} 门课，{groups[0].Label}最多（{groups[0].Count} 份）。"
                : $"作业里 {groups[0].Label}的有 {groups[0].Count} 份。",
            Cards = [card],
            Interpretation = interpretation,
            Suggestions = ["作业提交率是多少", "有哪些作业还没批"]
        };
    }

    private static bool IsUnsubmitted(string status)
        => status.Contains('未', StringComparison.Ordinal)
           || status.Contains('没', StringComparison.Ordinal)
           || status.Contains("没人", StringComparison.Ordinal);

    /* ───────────────────────── 通用 ───────────────────────── */

    private static AiToolResult MetricCard(
        string big,
        string unit,
        string title,
        string reply,
        string interpretation,
        IEnumerable<string> suggestions)
        => new()
        {
            Reply = reply,
            Interpretation = interpretation,
            Cards =
            [
                new AiCard
                {
                    Type = "metric",
                    Title = title,
                    Big = big,
                    BigUnit = unit,
                    Tone = "brand",
                    Subtitle = interpretation
                }
            ],
            Suggestions = suggestions.ToList()
        };
}
