using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Application.Ai;

/// <summary>只读工具参数定义（类型只有 string / int / date，够用且易被大模型填写）</summary>
public sealed record AiToolArg(string Name, string Desc, bool Required = false, string Type = "string");

/// <summary>只读工具定义</summary>
public sealed record AiToolDefinition(
    string Name,
    string Title,
    string Desc,
    string[] Roles,
    AiToolArg[] Args);

/// <summary>
/// 代办动作定义。
///
/// ═══ 它不只是「跳转卡」了 ═══
/// 早期这套定义只用来渲染「去哪个页面做什么」的跳转草稿；现在补了四个字段，
/// 它同时是一份**可执行声明**：加一个动作只加一行数据，不写一个 if。
///
/// 关键收敛（不要新建一套表）：Code / Label / RequiredFields / 跳转路径本来就在声明写动作，
/// 缺的只是 Endpoint（<see cref="Method"/> + <see cref="Path"/>）、<see cref="Tier"/>、
/// <see cref="Guards"/>、<see cref="Receipt"/>。
/// </summary>
public sealed record AiTodoDefinition(
    string Code,
    string Title,
    string Desc,
    string MiniPage,
    string WebRoute,
    string[] Roles,
    string[] RequiredFields)
{
    /// <summary>档位：L0 免确认 / L1 确认后执行 / L2 只跳转（见 <see cref="AiTier"/>）</summary>
    public string Tier { get; init; } = AiTier.Jump;

    /// <summary>执行到哪个**既有**端点（绝不新增业务写接口）；L2 为空</summary>
    public string? Method { get; init; }

    /// <summary>路径模板，占位符形如 <c>{id:schedule}</c></summary>
    public string? Path { get; init; }

    /// <summary>解析器键：schedule / leaveRequest / submission / homework / course / confirmation / subscriptions / audience / none</summary>
    public string? Resolve { get; init; }

    /// <summary>
    /// 请求体模板。<c>{arg:原因键}</c> 走字符串（自动 JSON 转义）、<c>{num:key}</c> 走数字、
    /// <c>{raw:key}</c> 走已序列化好的 JSON 片段。
    /// </summary>
    public string? Body { get; init; }

    /// <summary>前置闸门编码（见 <see cref="AiActionGuards"/>）；以源码状态机为准</summary>
    public string[] Guards { get; init; } = [];

    /// <summary>执行后回执模板，占位符是解析出来的事实标签（如 <c>{课次}</c>）</summary>
    public string? Receipt { get; init; }

    /// <summary>会影响到谁（确认卡必须写明，例如「会通知该学员家长」）</summary>
    public string? Impact { get; init; }

    /// <summary>
    /// 「去处理」跳过去之后要落在页面里的哪个落点（lesson / homework / scan / profile…）。
    /// 空 = 只到页面级。前端只实现自己认得的码，未实现的码一律降级成「参数交接提示」。
    /// </summary>
    public string Anchor { get; init; } = string.Empty;

    /// <summary>可被确认执行 = 既不是 L2，也真的配了端点</summary>
    public bool Executable => Tier != AiTier.Jump
                              && !string.IsNullOrWhiteSpace(Method)
                              && !string.IsNullOrWhiteSpace(Path);
}

/// <summary>
/// AI 能力目录 —— 单一事实来源，前端能力面板与后端路由都读这里。
///
/// ⚠️ 安全契约（2026-10 起更新）：
///   1. <see cref="Tools"/> 里的工具**全部只读**，实现见 AiToolkit；
///   2. <see cref="Todos"/> 里的动作分三档：L2 只生成跳转草稿；L0/L1 可执行，
///      但 L1 **必须先出确认卡、由用户点击才执行**，且执行一律转发到既有端点
///      （保留权限校验、操作日志、状态机闸门），绝不在 AI 侧直接调 Application service；
///   3. 新增写动作 = 在 <c>AiCatalog.Actions.cs</c> 里加一行数据。
///      加动作**不允许**改 AiChatService / AiActionService 的分支逻辑 ——
///      一旦按动作写分支，第十个动作就要写第十个 if。
/// </summary>
public static partial class AiCatalog
{
    // ⚠️ 这三个刻意用**属性**而不是 static readonly 字段。
    // 静态字段的初始化顺序跨 partial 文件是不确定的：Tools（本文件）与 Todos（Actions.cs）
    // 都要用它们，写成字段时编译器若先把 Actions.cs 的初始化跑起来，
    // Teacher 还是 null → TypeInitializationException，整个 AiCatalog 直接炸。
    // 属性在**调用时**求值，天然免疫顺序问题。
    private static string[] Teacher => [AppConstants.Role.SuperAdmin, AppConstants.Role.TenantAdmin, AppConstants.Role.Teacher];
    private static string[] Student => [AppConstants.Role.SuperAdmin, AppConstants.Role.TenantAdmin, AppConstants.Role.Student];

    /// <summary>
    /// 解析器键 → 「去处理」的页内落点。落点跟着**解析的是哪种实体**走，不跟着动作走：
    /// 30 个动作共用 11 个解析器，这里也只需一张表，加动作仍然不用加分支。
    /// 返回空 = 这个动作解析不出「哪一条」，前端只做参数交接提示，绝不假装定位。
    /// </summary>
    public static string AnchorFor(string? resolve) => resolve switch
    {
        "schedule" or "schedule+time" or "course+students+time" => "lesson",
        "homework" or "course+deadline" or "submission" => "homework",
        "leaveRequest" => "leave",
        "confirmation" => "confirm",
        _ => string.Empty
    };
    private static string[] Parent => [AppConstants.Role.SuperAdmin, AppConstants.Role.TenantAdmin, AppConstants.Role.Parent];

    /// <summary>
    /// 学生维度的只读工具（课时/出勤/作业/反馈）对三种角色都开放：
    /// 老师说姓名查学员，家长按「我的孩子」查、学生只查本人。
    /// 边界不在角色白名单，而在<b>按记录</b>的 <c>CanAccessStudentAsync</c> —— 这才是正确的校验层，
    /// 白名单只负责「这个角色能不能用这类能力」。
    /// </summary>
    private static readonly string[] StudentScoped =
        Teacher.Concat(Student).Concat(Parent).Distinct().ToArray();

    /* ───────────────────────── 只读工具 ───────────────────────── */

    public static readonly IReadOnlyList<AiToolDefinition> Tools =
    [
        new("teacher_overview", "今日概览",
            "老师今天几节课、待处理作业与请假数量、下一节课是什么",
            Teacher,
            []),

        new("today_schedule", "今天的课",
            "某一天的课次列表：时间、课程、学生数、状态。**只管课表本身** —— "
            + "问「还有哪些事要处理」「今天什么没做」这类概览/待办，用 teacher_overview，不要用这个",
            Teacher,
            [new("date", "哪一天：今天/明天/昨天/后天/2026-10-24（不填就是今天）", false, "date")]),

        new("range_schedule", "时间段课表",
            "某个时间范围内的课次：本周、下周、近七天、某月等",
            Teacher,
            [
                new("range", "范围：today/tomorrow/yesterday/this_week/next_week/week_after_next/last_week/week_before_last/this_weekend/next_weekend/last_weekend/this_month/next_month/last_month/7d/30d", false),
                new("student", "学员姓名，只看某个学生的课（可空）", false),
                new("from", "起始日期 yyyy-MM-dd（range 缺失时生效）", false, "date"),
                new("to", "结束日期 yyyy-MM-dd（含当天）", false, "date")
            ]),

        new("student_hours", "学生剩余课时",
            "按学生姓名查各课程剩余课时、已购课时",
            StudentScoped,
            [new("student", "学生姓名（可只给姓；家长/学生可不填，默认自己的孩子/本人）", false)]),

        new("student_attendance", "学生出勤",
            "某个学生的出勤统计：总课次、出勤、迟到、请假、缺勤、出勤率",
            StudentScoped,
            [
                new("student", "学生姓名（家长/学生可不填）", false),
                new("range", "统计范围 this_month/last_month/30d/90d", false)
            ]),

        new("student_homework", "学生作业",
            "某个学生最近的作业与完成情况",
            StudentScoped,
            [new("student", "学生姓名（家长/学生可不填）", false)]),

        new("student_feedback", "课堂反馈",
            "某个学生最近的学习记录/课堂反馈（表现、薄弱点、下阶段计划、评分）",
            StudentScoped,
            [new("student", "学生姓名（家长/学生可不填）", false)]),

        new("homework_board", "作业看板",
            "老师视角的作业列表：待批改数量、最近布置的作业",
            Teacher,
            [new("status", "todo/待批改/已结束，可空", false)]),

        new("leave_board", "请假待批",
            "待审批的请假申请列表",
            Teacher,
            []),

        new("student_list", "我的学员",
            "当前老师名下花名册的学员清单与总人数（不是课程数）",
            Teacher,
            []),

        new("course_list", "课程清单",
            "当前老师带的所有课程及每门课的学员人数（问「几门课」用这个；问「几个学生」不要用）",
            Teacher,
            []),

        // ⚠️ 这个工具是「能力上限」而不是「又一种问法」。
        // 上面那些工具各固定一种结果的形状；query 把能力拆成
        // 实体（student/schedule/homework）× 指标（count/list/sum/avg/rate）
        // + 分组 + 排序，覆盖「谁课时最少」「每门课各几节」「作业提交率」
        // 这类组合问法。**新增这类问法不需要再加工具、再加分支。**
        // 只对老师开放：家长/学生的课次接口在后端没有按归属过滤，
        // 放开就等于把全机构课表暴露给他们。
        new("query", "组合查询",
            "按「实体 + 指标」自由组合查询，支持计数、清单、合计、平均、提交率，以及按课程/年级/天/状态分组和排序。" +
            "具体工具表达不了的问法用它：谁剩下的课时最少、每门课各几节、作业提交率多少、只看已完成的课",
            Teacher,
            [
                new("entity", "必填。实体：student（学员/学生/花名册）、schedule（课次/排课/课表）、homework（作业）", true),
                new("metric", "必填。指标：count 数量、list 清单/名单、sum 合计、avg 平均、rate 提交率。" +
                              "student 支持 count/list/sum/avg；schedule 支持 count/list；homework 支持 count/list/rate", true),
                new("group", "分组：course 按课程、grade 按年级、day 按天、status 按状态。可空", false),
                new("order", "排序：hours_asc 课时从少到多、hours_desc 课时从多到少、value_desc、time_asc、time_desc。可空", false),
                new("range", "时间范围（只有 schedule 用）：today/this_week/next_week/week_after_next/last_week/week_before_last/this_weekend/next_weekend/last_weekend/this_month/last_month/7d/30d，可空则默认 this_week", false),
                new("from", "起始日期 yyyy-MM-dd（range 缺失时生效）", false, "date"),
                new("to", "结束日期 yyyy-MM-dd（含当天）", false, "date"),
                new("student", "学员姓名，用于把范围收窄到某个人", false),
                new("course", "课程名，schedule 与 homework 可筛", false),
                new("status", "状态：schedule 可用 待上课/已完成/已取消/已请假；homework 可用 待批改/未提交", false),
                new("limit", "返回条数上限，默认 10，最大 50", false, "int")
            ]),

        new("parent_children", "我的孩子",
            "家长名下孩子的剩余课时与基本信息",
            Parent,
            []),

        new("my_dashboard", "我的学习首页",
            "学生本人的**整体概览**（课时余额 + 下一节课 + 待做作业数三合一）。" +
            "只在用户问「我整体什么情况 / 我这阵子怎么样 / 首页」时用；" +
            "如果问的是**某一类**（作业有哪些、出勤、课堂反馈），用对应的 student_* 工具，别用这条笼统地盖过去",
            Student,
            [])
    ];

    /* ───────────────────────── 代办 / 写动作 ───────────────────────── */
    // 定义搬到 AiCatalog.Actions.cs：现在是 30 条带档位、端点、闸门、回执的声明，
    // 留在这里会把「只读工具」和「写动作」两套契约搅在一起。

    /* ───────────────────────── 角色能力面板 ───────────────────────── */

    /// <param name="sampleStudent">
    /// 一个**本租户真实存在**的学员姓名，仅用于示例问法。
    /// 早期版本把示例名硬编码成「林小满」，而库里根本没有这个学员 ——
    /// 用户照着示例点一下，得到的是「没找到叫林小满的学生」。示例必须来自真实数据。
    /// </param>
    public static AiCapabilityDto CapabilitiesFor(string role, bool localOnly, string? sampleStudent = null)
    {
        var tools = Tools.Where(t => t.Roles.Contains(role)).ToArray();
        var todos = Todos.Where(t => t.Roles.Contains(role)).ToArray();

        return new AiCapabilityDto
        {
            Role = role,
            LocalOnly = localOnly,
            Ask = tools.Select(t => new AiCapabilityItem
            {
                Code = t.Name,
                Title = t.Title,
                Desc = t.Desc,
                Sample = SampleFor(t.Name, sampleStudent)
            }).ToList(),
            Act = todos.Select(t => new AiCapabilityItem
            {
                Code = t.Code,
                Title = t.Title,
                Desc = t.Desc,
                Sample = SampleForTodo(t.Code)
            }).ToList()
        };
    }

    /// <summary>首屏建议问法：按角色给 4 条，全部落在真实只读工具上</summary>
    public static List<string> StarterQuestions(string role, string? sampleStudent = null) => role switch
    {
        AppConstants.Role.Teacher => TeacherStarters(sampleStudent),
        AppConstants.Role.Parent =>
        [
            "孩子还剩多少课时",
            "孩子这个月出勤怎么样",
            "孩子最近的作业完成情况",
            "孩子最近的课堂反馈怎么样"
        ],
        AppConstants.Role.Student =>
        [
            "我还剩多少课时",
            "下一节课是什么时候",
            "我还有哪些作业没做",
            "这个月我出勤怎么样"
        ],
        _ =>
        [
            "今天有几节课",
            "这周的课表",
            "有哪些待批作业",
            "有多少请假待审批"
        ]
    };

    /// <summary>
    /// 老师首屏 4 条：有真实学员姓名时才给「点名查课时」那条，
    /// 否则退成不需要姓名的问法，避免示例本身就跑不通。
    /// </summary>
    private static List<string> TeacherStarters(string? sampleStudent)
    {
        var list = new List<string> { "今天有几节课？", "这周课表排得怎么样" };

        if (!string.IsNullOrWhiteSpace(sampleStudent))
        {
            list.Add($"看一下{sampleStudent}还剩多少课时");
            list.Add("有哪些作业还没批");
        }
        else
        {
            list.Add("有哪些作业还没批");
            list.Add("有多少请假待我审批");
        }

        return list;
    }

    private static string SampleFor(string tool, string? sampleStudent)
    {
        // 拿不到真实姓名时用中性词「学生」（已在 StopWords 里），
        // 这样示例问法仍然语义正确，只是会正常地反问「要查谁的」。
        var who = string.IsNullOrWhiteSpace(sampleStudent) ? "学生" : sampleStudent;

        return tool switch
        {
            "teacher_overview" => "今天有几节课，还有什么没处理？",
            "today_schedule" => "今天的课怎么排的",
            "range_schedule" => "这周课表给我看看",
            "student_hours" => $"{who}还剩多少课时",
            "student_attendance" => $"{who}这个月出勤怎么样",
            "student_homework" => $"{who}的作业完成情况",
            "student_feedback" => $"{who}最近课堂表现怎么样",
            "homework_board" => "有哪些作业还没批",
            "leave_board" => "有多少请假待我审批",
            "course_list" => "我带了哪些课",
            "query" => "谁剩下的课时最少",
            "student_list" => "我有几个学生",
            "parent_children" => "孩子还剩多少课时",
            "my_dashboard" => "我还剩多少课时",
            _ => "今天有什么安排"
        };
    }

    private static string SampleForTodo(string code) => code switch
    {
        "schedule.create" => "帮我安排一节课",
        "homework.publish" => "我要布置作业",
        "notice.publish" => "发一条停课通知",
        "schedule.cancel" => "把这节课取消掉",
        "feedback.write" => "我要写这节课的反馈",
        "schedule.leave" => "明天这节课请假",
        _ => "帮我办件事"
    };

    public static AiToolDefinition? FindTool(string? name)
        => string.IsNullOrWhiteSpace(name) ? null : Tools.FirstOrDefault(t => t.Name == name);

    public static AiTodoDefinition? FindTodo(string? code)
        => string.IsNullOrWhiteSpace(code) ? null : Todos.FirstOrDefault(t => t.Code == code);
}
