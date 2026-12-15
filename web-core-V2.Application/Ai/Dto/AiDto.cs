namespace web_core_V2.Application.Ai.Dto;

/// <summary>
/// AI 对话入参。
/// 说明：只有「对话」这一个写入口，且它**不写业务库**——
/// 返回的代办卡仅描述「应该去哪个页面做什么」，由用户在原业务页面自己提交。
/// </summary>
public sealed class AiChatInput
{
    /// <summary>会话 Id（首次为空，服务端新建并回传，用于多轮上下文）</summary>
    public string? ConversationId { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// 跳过本地规则前置，强制问一次大模型。
    ///
    /// 只给**门禁/灰度**用：要证明「前置的答案和模型一致」，唯一硬证据就是同一条问法
    /// 两条路径各跑一次再比对。由 <c>X-AI-Force-Model: 1</c> 请求头注入，
    /// <c>[JsonIgnore]</c> 保证它不能被请求体直接设置（生产环境控制器也会忽略这个头）。
    /// </summary>
    [global::System.Text.Json.Serialization.JsonIgnore]
    public bool ForceModel { get; set; }
}

/// <summary>AI 对话响应（前端按 cards 渲染，不解析自由文本）</summary>
public sealed class AiChatResult
{
    public string ConversationId { get; set; } = string.Empty;

    /// <summary>回答正文（已由服务端按真实数据拼装，不含幻觉内容）</summary>
    public string Reply { get; set; } = string.Empty;

    /// <summary>
    /// 轨道：ask = 只读问答；act = 代办；confirm = 确认后执行；refuse = 越界拒绝；
    /// safety = 内容安全拦截；dropped = 识别到但没做。
    /// </summary>
    public string Track { get; set; } = "ask";

    /// <summary>本次命中的只读工具名（未命中为空，前端可做「依据」标注）</summary>
    public string? ToolName { get; set; }

    public List<AiCard> Cards { get; set; } = [];

    /// <summary>
    /// 逐意图的结果清单。
    ///
    /// 为什么必须是一份清单：早期只有「一个 tool 位 + 一个 todo 位」，
    /// 「取消明天的课再帮我看看作业」的后半句会**无声蒸发** ——
    /// 答错还能被发现，少答一句用户往往察觉不到，比答非所问更危险。
    ///
    /// 约定：<c>Results[0]</c> 与顶层的 Reply / Cards / ToolName 同源（兼容只认顶层的老前端）；
    /// 每一段要么给出结果，要么把 <see cref="AiResultItem.Skipped"/> 写成「为什么没做」，
    /// **不允许留空**。第二件事不许静默消失是本契约的硬约束。
    /// </summary>
    public List<AiResultItem> Results { get; set; } = [];

    /// <summary>
    /// 本次调用遇到的问题；空 = 一切正常。
    /// 熔断/超时/解析失败原本对用户是同一句「没能连上助手」，用户不知道该重试还是换问法。
    /// </summary>
    public AiFailure? Failure { get; set; }

    /// <summary>追问建议（由命中工具决定，帮助用户继续问）</summary>
    public List<string> Suggestions { get; set; } = [];

    /// <summary>
    /// 本次「实际理解成什么」的回显，如 <c>课次 · 本周 10-19~10-25 · 按课程分组</c>。
    ///
    /// 答非所问最难受的地方不是错，而是**错得看不出来**：数字真、范围错，
    /// 用户没法判断这是不是自己问的那件事。把它显式写出来之后，
    /// 错理解会当场暴露，用户一句话就能纠正，而不是反复换问法去猜。
    /// 未命中工具（闲聊/兜底）时为空。
    /// </summary>
    public string? Interpretation { get; set; }

    /// <summary>true = 未接大模型，走本地规则引擎（能力受限但数据真实）</summary>
    public bool LocalOnly { get; set; }

    /// <summary>
    /// 这条回答是怎么来的：<c>model</c> 模型规划 / <c>local</c> 本地前置 /
    /// <c>local-fallback</c> 模型不可用时的本地兜底。
    ///
    /// 与 <see cref="LocalOnly"/> 不是一回事：前置命中时模型是好的、只是没调用，
    /// 答的是同等质量的答案，前端**不该**弹「降级模式」提示；而 fallback 要弹。
    /// </summary>
    public string Route { get; set; } = "model";
}

/// <summary>结果卡片。Type 决定前端渲染形态，服务端保证字段齐备。</summary>
public sealed class AiCard
{
    /// <summary>metric（单个大数字）/ list（条目列表）/ todo（代办草稿）/ confirm（确认后执行）/ receipt（回执）/ empty（无数据）</summary>
    public string Type { get; set; } = "list";

    public string Title { get; set; } = string.Empty;

    public string? Subtitle { get; set; }

    public List<AiCardRow> Rows { get; set; } = [];

    /// <summary>metric 卡的大数字（如「12.5」）</summary>
    public string? Big { get; set; }

    /// <summary>metric 卡的数字后缀（如「课时」）</summary>
    public string? BigUnit { get; set; }

    /// <summary>语义色档：ok / warn / mute / brand</summary>
    public string? Tone { get; set; }

    /// <summary>todo 卡的跳转凭据</summary>
    public AiTodo? Todo { get; set; }

    /// <summary>confirm 卡的确认凭据（Tier=L1 时才有）</summary>
    public AiConfirm? Confirm { get; set; }
}

/// <summary>
/// 一句话里的一个意图及其结果。
/// 见 <see cref="AiChatResult.Results"/> 上的说明：每一段都必须有结果或明说没做。
/// </summary>
public sealed class AiResultItem
{
    /// <summary>用户原话里对应的那一段（切分后的原文，便于用户对照）</summary>
    public string Intent { get; set; } = string.Empty;

    /// <summary>ask / act / confirm / refuse / safety / dropped</summary>
    public string Track { get; set; } = "ask";

    public string Reply { get; set; } = string.Empty;

    public string? Interpretation { get; set; }

    public string? ToolName { get; set; }

    public List<AiCard> Cards { get; set; } = [];

    /// <summary>这一段的追问建议（只有主意图会给）</summary>
    public List<string> Suggestions { get; set; } = [];

    /// <summary>
    /// 非空 = 这一段**没有执行**，值就是给用户看的原因。
    /// 允许空回复，但不允许「既没结果也没原因」—— 那就是静默丢弃。
    /// </summary>
    public string? Skipped { get; set; }
}

/// <summary>调用失败的人话描述。Kind 决定文案，前端据此决定给不给「重试」。</summary>
public sealed class AiFailure
{
    /// <summary>timeout / circuit_open / parse_fail / unauthorized / server / rate_limited / empty / model_off</summary>
    public string Kind { get; set; } = "server";

    /// <summary>给用户看的一句话</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>true = 这次没有答案（只能重试或换问法）；false = 有答案但降级了（本地规则兜的）</summary>
    public bool Fatal { get; set; }

    /// <summary>重试入口要重发的那句话（原样回传，前端一键重发用）</summary>
    public string RetryMessage { get; set; } = string.Empty;
}

/// <summary>
/// 确认卡的执行凭据。
/// 安全约束：Ticket 是一次性幂等键，5 分钟过期，绑定「用户 + 会话 + 动作 + 参数指纹」，
/// 换人、换参数、隔太久都点不动。
/// </summary>
public sealed class AiConfirm
{
    public string Ticket { get; set; } = string.Empty;

    /// <summary>动作编码（如 schedule.cancel）</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>档位：L1（确认后执行）/ L0（免确认）</summary>
    public string Tier { get; set; } = "L1";

    /// <summary>参数原样回显 —— 这一屏是用户唯一的纠错机会，一个字段都不许省</summary>
    public List<AiCardRow> Preview { get; set; } = [];

    /// <summary>执行后会发生什么（会通知谁、能不能撤回）</summary>
    public string? Impact { get; set; }

    /// <summary>过期时刻（本地时间）</summary>
    public DateTime ExpiresAt { get; set; }

    public string ConfirmText { get; set; } = "确认执行";

    public string CancelText { get; set; } = "不要了";
}

/// <summary>动作执行回执</summary>
public sealed class AiActionReceipt
{
    public bool Ok { get; set; }

    /// <summary>失败时是**后端闸门原文**（「该课次已开始，不能取消」），不能吞成「操作失败」</summary>
    public string Message { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    /// <summary>执行后回查的真实状态（不回显用户说了什么）</summary>
    public List<AiCardRow> Facts { get; set; } = [];

    public List<AiCard> Cards { get; set; } = [];
}

/// <summary>卡片内一行</summary>
public sealed class AiCardRow
{
    public string Label { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;

    public string? Hint { get; set; }

    /// <summary>值色档：ok / warn / mute / brand</summary>
    public string? Tone { get; set; }
}

/// <summary>
/// 代办草稿。
/// ⚠️ 安全边界：这里**只描述**要做什么、去哪做、做哪一条，绝不携带可被直接提交的完整请求。
/// 用户点击「去处理」后进入原业务页面，参数只用于**定位与表单预填**，最终提交仍由该页面走原有校验链路。
/// </summary>
public sealed class AiTodo
{
    /// <summary>动作编码（如 schedule.create），与前端目标页一一对应</summary>
    public string Action { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Desc { get; set; } = string.Empty;

    /// <summary>小程序页面路径（如 /pages/schedule/schedule）</summary>
    public string MiniPage { get; set; } = string.Empty;

    /// <summary>Web 路由（如 /schedules）</summary>
    public string WebRoute { get; set; } = string.Empty;

    /// <summary>表单预填参数（中文标签，仅展示用）</summary>
    public Dictionary<string, string> Fields { get; set; } = [];

    /// <summary>还缺哪些必填信息（用户需在目标页补齐）</summary>
    public List<string> Missing { get; set; } = [];

    /// <summary>页内落点编码（lesson / homework / scan / profile…）；空 = 只能到页面级</summary>
    public string Anchor { get; set; } = string.Empty;

    /// <summary>已解析出的业务主键，键名与 AiTodoDefinition.Resolve 的实体名同源。
    /// 值转字符串：long 过 JS 会丢精度。</summary>
    public Dictionary<string, string> Ids { get; set; } = [];

    /// <summary>参数原样（英文规范键），供目标页做名称匹配与预填。中文标签只给人看，不适合当匹配键。</summary>
    public Dictionary<string, string> Params { get; set; } = [];

    /// <summary>时间范围 yyyy-MM-dd，由 AiToolkit.ParseRange 算出 —— 与 AI 回复里的口径同源，不在前端重算日期</summary>
    public string From { get; set; } = string.Empty;

    public string To { get; set; } = string.Empty;
}

/// <summary>能力清单（前端「我能做什么」面板用）</summary>
public sealed class AiCapabilityDto
{
    public string Role { get; set; } = string.Empty;

    /// <summary>可问的问题示例</summary>
    public List<AiCapabilityItem> Ask { get; set; } = [];

    /// <summary>可代办的事项</summary>
    public List<AiCapabilityItem> Act { get; set; } = [];

    /// <summary>是否已接大模型（false = 本地规则模式）</summary>
    public bool LocalOnly { get; set; }
}

public sealed class AiCapabilityItem
{
    public string Code { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Desc { get; set; } = string.Empty;

    /// <summary>示例问法（点击直接发送）</summary>
    public string Sample { get; set; } = string.Empty;
}


/// <summary>确认/取消的入参</summary>
public sealed class AiConfirmInput
{
    /// <summary>票据所属会话（服务端会校验，不匹配则拒绝）</summary>
    public string? ConversationId { get; set; }
}
