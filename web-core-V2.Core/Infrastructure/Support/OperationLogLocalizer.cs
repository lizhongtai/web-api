namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// 操作日志模块名与动作名中文化映射器（写入时规范为中文，查询历史英文日志时自动翻译为中文）
/// </summary>
public static class OperationLogLocalizer
{
    private static readonly Dictionary<string, string> ModuleMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Student"] = "学员管理",
        ["Teacher"] = "教师管理",
        ["Parent"] = "家长管理",
        ["ParentConfirmation"] = "家长确认",
        ["Course"] = "课程管理",
        ["Schedule"] = "排课管理",
        ["ScheduleRule"] = "周期排课",
        ["Attendance"] = "考勤签到",
        ["Homework"] = "作业管理",
        ["Notice"] = "教务公告",
        ["Study"] = "学习反馈",
        ["System"] = "系统管理",
        ["Auth"] = "账号认证",
        ["Report"] = "学习报告",
        ["Message"] = "消息通知",
        ["Export"] = "数据导出",
        ["File"] = "文件资料",
        ["Ai"] = "AI 助手"
    };

    private static readonly Dictionary<string, string> ActionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Create"] = "新增",
        ["Update"] = "编辑",
        ["Delete"] = "删除",
        ["Save"] = "保存",
        ["SignIn"] = "学员签到",
        ["SignOut"] = "学员签退",
        ["CreateQrCode"] = "生成签到码",
        ["QrCodeSignIn"] = "扫码签到",
        ["AddStudent"] = "学员入班",
        ["RemoveStudent"] = "移出课程",
        ["Publish"] = "发布公告",
        ["Revoke"] = "撤回公告",
        ["SetTop"] = "置顶切换",
        ["Handle"] = "审批处理",
        ["BindStudent"] = "绑定学员",
        ["UnbindStudent"] = "解绑学员",
        ["Cancel"] = "取消排课",
        ["Reschedule"] = "调整排课",
        ["Generate"] = "批量生成排课",
        ["Leave"] = "提交请假",
        ["ApproveLeave"] = "审批请假",
        ["Makeup"] = "安排补课",
        ["Start"] = "开始上课",
        ["Complete"] = "完成结课",
        ["Assign"] = "派发作业",
        ["Submit"] = "提交作业",
        ["Review"] = "批改作业",
        ["ClassRecord"] = "填写课堂反馈",
        ["CreateWrongQuestion"] = "新增错题",
        ["UpdateWrongQuestion"] = "编辑错题",
        ["DeleteWrongQuestion"] = "删除错题",
        ["CreateUser"] = "新增账号",
        ["UpdateUser"] = "编辑账号",
        ["CreateRole"] = "新增角色",
        ["AssignRoles"] = "分配角色",
        ["AssignRoleMenus"] = "配置菜单权限",
        ["Login"] = "登录系统",
        ["Logout"] = "退出登录",
        ["ChangePassword"] = "修改密码"
    };

    public static string TranslateModule(string? module)
    {
        if (string.IsNullOrWhiteSpace(module)) return "系统操作";
        return ModuleMap.TryGetValue(module.Trim(), out var zh) ? zh : module.Trim();
    }

    public static string TranslateAction(string? action)
    {
        if (string.IsNullOrWhiteSpace(action)) return "操作";
        return ActionMap.TryGetValue(action.Trim(), out var zh) ? zh : action.Trim();
    }

    /// <summary>根据中文关键词反查对应的英文模块/动作名，方便查询历史英文日志</summary>
    public static List<string> ExpandSearchTerms(string keyword)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { keyword.Trim() };
        foreach (var (en, zh) in ModuleMap)
        {
            if (zh.Contains(keyword, StringComparison.OrdinalIgnoreCase)) terms.Add(en);
        }
        foreach (var (en, zh) in ActionMap)
        {
            if (zh.Contains(keyword, StringComparison.OrdinalIgnoreCase)) terms.Add(en);
        }
        return [.. terms];
    }
}
