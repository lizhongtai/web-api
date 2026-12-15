using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Application.Ai;

/// <summary>
/// 写动作注册表（30 条）。
///
/// ═══ 读这份文件的正确姿势 ═══
/// 每一行是一个「实体 × 操作」，不是一条 if 分支。加动作 = 加一行；
/// 执行链（解析 → 校验 → 出卡 → 消费 → 转发）对全部动作只有一条。
///
/// ═══ 档位怎么定的 ═══
/// 四条判据全满足才进 L1：① 对象能解析成唯一 ID；② 单条而非批量；
/// ③ 有反向或覆盖操作；④ 执行后能立刻看到结果。
/// 任一不满足就留 L2 —— **宁可多点一次跳转，也不要替用户做一个他其实没确认的事**。
///
/// ═══ 边界 ═══
/// 不含管理类端点（教师账号、租户配置、权限、导出任务）：那些不是「用户在对话里要办的事」，
/// 强行纳入只会把模型的选择面撑大，提高选错的概率。
/// </summary>
public static partial class AiCatalog
{
    private static string[] Everyone => Teacher.Concat(Student).Concat(Parent).Distinct().ToArray();

    public static readonly IReadOnlyList<AiTodoDefinition> Todos =
    [
        /* ─────────────── L0 · 免确认（幂等，无业务后果） ─────────────── */

        new("message.read_all", "消息全部标为已读",
            "把站内未读消息一次性标为已读",
            "/pages/notice/notice", "/messages",
            Everyone, [])
        {
            Tier = AiTier.Free,
            Method = "POST",
            Path = "/api/messages/read-all",
            Resolve = "none",
            Receipt = "已把未读消息全部标为已读",
            Impact = "只影响你自己的未读角标，不通知任何人"
        },

        new("notification.subscribe", "保存订阅提醒",
            "开启或关闭某一类订阅消息提醒",
            // 开关本身长在「资料与订阅」页，我的页里只有一个跳过去的入口
            "/pages/profile-edit/profile-edit", "",
            Everyone, ["订阅项"])
        {
            Tier = AiTier.Free,
            Method = "POST",
            Path = "/api/messages/subscriptions",
            Resolve = "subscriptions",
            Body = """{"templateCodes":{raw:subscriptions}}""",
            Receipt = "已保存订阅偏好：{订阅项}",
            Impact = "只改你自己的提醒设置，可随时再改回来"
        },

        /* ─────────────── L1 · 老师侧（确认后执行） ─────────────── */

        new("schedule.cancel", "取消一节课",
            "取消某个课次并填写原因",
            "/pages/schedule/schedule", "/schedules",
            Teacher, ["课次", "原因"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules/{id:schedule}/cancel",
            Resolve = "schedule",
            Body = """{"reason":"{arg:reason}"}""",
            Guards = ["schedule_not_started"],
            Receipt = "已取消 {课次}",
            Impact = "学员与家长会收到取消通知"
        },

        new("schedule.reschedule", "调课",
            "把某个课次挪到新的时间",
            "/pages/schedule/schedule", "/schedules",
            Teacher, ["课次", "时间", "原因"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules/{id:schedule}/reschedule",
            Resolve = "schedule+time",
            Body = """{"newStartTime":"{arg:newStart}","newEndTime":"{arg:newEnd}","reason":"{arg:reason}"}""",
            Guards = ["schedule_not_started"],
            Receipt = "已把 {课次} 挪到 {新时段}",
            Impact = "会通知该课次的学员与家长"
        },

        new("schedule.makeup", "补课",
            "给某个课次的学员安排一节补课",
            // 小程序里没有补课入口：留空让「去处理」如实说「这一步要在网页端完成」，
            // 把人丢到课表页却哪儿都点不了，比一句实话更让人以为 AI 在敷衍
            "", "/schedules",
            Teacher, ["课次", "时间", "原因"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules/{id:schedule}/makeup",
            Resolve = "schedule+time",
            Body = """{"studentId":{num:student},"newStartTime":"{arg:newStart}","newEndTime":"{arg:newEnd}","reason":"{arg:reason}"}""",
            Guards = ["schedule_exists"],
            Receipt = "已为 {学员} 安排补课 {新时段}",
            Impact = "新增一节补课，取消它即可撤销"
        },

        new("schedule.start", "开始上课",
            "把待上课的课次切到进行中",
            "/pages/schedule/schedule", "/schedules",
            Teacher, ["课次"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules/{id:schedule}/start",
            Resolve = "schedule",
            Guards = ["schedule_scheduled"],
            Receipt = "已开始 {课次}",
            Impact = "开始后学员才能自助签到"
        },

        new("schedule.complete", "结束本节课",
            "结课并把未签到的学员标记为缺勤",
            "/pages/schedule/schedule", "/schedules",
            Teacher, ["课次"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules/{id:schedule}/complete",
            Resolve = "schedule",
            Body = """{"markAbsent":{arg:markAbsent}}""",
            Guards = ["schedule_in_progress"],
            Receipt = "已结束 {课次}",
            Impact = "未签到的学员会被记为缺勤，并影响课时结算"
        },

        new("schedule.create", "安排一节课",
            "按课程、学员和时间新建一个课次",
            "/pages/schedule/schedule", "/schedules",
            Teacher, ["课程", "时间", "学生"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules",
            Resolve = "course+students+time",
            Body = """{"courseId":{num:course},"studentIds":{raw:students},"startTime":"{arg:newStart}","endTime":"{arg:newEnd}","location":"{arg:location}"}""",
            Guards = [],
            Receipt = "已为 {课程} 排课 {新时段}（{学员}）",
            Impact = "新排的课会通知学员；取消它即可撤销"
        },

        new("leave.approve", "审批请假",
            "同意或驳回某条待审批的请假申请",
            // 批准/驳回的按钮只在请假列表里，课表页看得到那节课却点不出结论
            "/pages/leave-list/leave-list", "/schedules",
            Teacher, ["学生", "结论", "备注"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules/leave-requests/{id:leaveRequest}/approve",
            Resolve = "leaveRequest",
            Body = """{"approved":{arg:approved},"approveRemark":"{arg:remark}"}""",
            Guards = ["leave_pending"],
            Receipt = "已{结论} {学员} 的请假（{课次}）",
            Impact = "会通知申请人与家长"
        },

        new("homework.review", "批改作业",
            "给某个学员的提交打分并写评语",
            "/pages/homework/homework", "/homework",
            Teacher, ["作业", "学生", "分数", "评语"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/homeworks/submissions/{id:submission}/review",
            Resolve = "submission",
            Body = """{"score":{num:score},"comment":"{arg:comment}"}""",
            Guards = ["submission_reviewable"],
            Receipt = "已批改 {学员} 的《{作业}》：{分数} 分",
            Impact = "学员与家长会看到批改结果"
        },

        new("homework.publish", "布置作业",
            "用户说「布置作业」「出份作业」「留个作业」都是这条：作业本体还不存在，要**新建**一份。"
            + "句子里出现学员名字（「给李四布置作业」）不改变这个判断 —— 学员只是新建时的附加信息，"
            + "要办的仍然是「把这份作业建出来」。手里已有某份作业、要派人才是 homework.assign。",
            "/pages/hw-publish/hw-publish", "/homework",
            Teacher, ["课程", "标题", "内容", "截止"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/homeworks",
            Resolve = "course+deadline",
            Body = """{"title":"{arg:title}","content":"{arg:content}","courseId":{num:course},"deadline":"{arg:deadline}"}""",
            Guards = [],
            Receipt = "已布置作业《{标题}》（{课程}，截止 {截止}）",
            Impact = "作业本体已建好；指派学员仍需到作业页操作（那是批量动作，不在对话里做）"
        },

        new("feedback.write", "写课次反馈",
            "给某个课次的学员写课堂反馈",
            "/pages/schedule/schedule", "/schedules",
            Teacher, ["课次", "反馈内容"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/study-records/class-record/{id:schedule}",
            Resolve = "schedule",
            Body = """{"summary":"{arg:content}","performance":"{arg:content}"}""",
            Guards = ["schedule_exists", "feedback_not_written"],
            Receipt = "已为 {课次} 保存课堂反馈",
            Impact = "会写进该课次全体学员的学习档案（重复执行会产生重复档案，故已加闸门）"
        },

        new("notice.publish", "发布通知",
            "给指定可见范围发布一条通知公告",
            "/pages/notice-publish/notice-publish", "/notices",
            Teacher, ["标题", "正文", "接收对象"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/notices",
            Resolve = "audience",
            Anchor = "notice",
            Body = """{"title":"{arg:title}","content":"{arg:content}","targetRoles":{raw:audience}}""",
            Guards = ["notice_has_content"],
            Receipt = "已发布通知《{标题}》，可见范围：{接收对象}",
            Impact = "发布后不可撤回，确认前请把标题、正文、接收对象逐项核对一遍"
        },

        /* ─────────────── L1 · 学生侧 ─────────────── */

        new("schedule.leave", "请假申请",
            "为某个课次提交请假并填写原因",
            "/pages/schedule/schedule", "/schedules",
            Student.Concat(Parent).Distinct().ToArray(), ["课次", "原因"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/schedules/{id:schedule}/leave",
            Resolve = "schedule",
            Body = """{"reason":"{arg:reason}"}""",
            Guards = ["schedule_not_started"],
            Receipt = "已提交 {课次} 的请假：{原因}",
            Impact = "学生账号绑定家长时，还需家长在确认单里同意才会到老师那里"
        },

        new("attendance.sign_in", "签到",
            "给已经开始的课次签到",
            "/pages/schedule/schedule", "/schedules",
            Student, ["课次"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/attendance/sign-in",
            Resolve = "schedule",
            Body = """{"scheduleId":{num:schedule}}""",
            Guards = ["schedule_started"],
            Receipt = "已签到 {课次}",
            Impact = "签到幂等，重复执行不会产生第二条记录"
        },

        new("homework.submit", "提交作业",
            "提交纯文本作业内容",
            "/pages/homework/homework", "/homework",
            Student, ["作业", "内容"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/homeworks/{id:homework}/submit",
            Resolve = "homework",
            Body = """{"content":"{arg:content}"}""",
            Guards = ["homework_open"],
            Receipt = "已提交《{作业}》",
            Impact = "重复提交会覆盖上一次；附件不能代传，要传图请到作业页"
        },

        new("homework.complete", "标记作业完成",
            "把某份作业标记为已完成并写备注",
            // 小程序的作业详情只有「提交内容」，没有「标记完成」这颗按钮
            "", "/homework",
            Student, ["作业", "备注"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/homeworks/{id:homework}/complete",
            Resolve = "homework",
            Body = """{"remark":"{arg:remark}"}""",
            Guards = ["homework_open"],
            Receipt = "已把《{作业}》标记为完成",
            Impact = "绑定家长时需要家长确认，会先生成确认单"
        },

        /* ─────────────── L1 · 家长侧 ─────────────── */

        new("confirmation.handle", "处理确认单",
            "同意或拒绝孩子发起的确认单",
            "/pages/confirm/confirm", "",
            Parent, ["结论", "备注"])
        {
            Tier = AiTier.Confirm,
            Method = "POST",
            Path = "/api/parent-confirmations/{id:confirmation}/handle",
            Resolve = "confirmation",
            Body = """{"approved":{arg:approved},"remark":"{arg:remark}"}""",
            Guards = ["confirmation_pending"],
            Receipt = "已{结论}：{事项}",
            Impact = "同意后会立即执行孩子发起的那件事（完成作业或请假），并通知老师"
        },

        /* ─────────────── L2 · 只跳转（批量 / 不可逆 / 非文本可表达） ─────────────── */

        new("schedule.generate", "生成周期排课",
            "按周期规则批量生成未来一段时间的课次",
            "", "/schedules",
            Teacher, ["天数"])
        {
            Tier = AiTier.Jump,
            Desc = "去网页端「排课」页按周期规则生成课次（一次几十条，批量且难回滚；小程序里没有生成入口）"
        },

        new("schedule.rule.save", "存/删周期规则",
            "维护周期排课规则，影响此后所有课次生成",
            "", "/schedules",
            Teacher, ["规则"])
        {
            Tier = AiTier.Jump,
            Desc = "去网页端「排课」页维护周期规则（规则体复杂，且会影响此后所有课次；小程序里没有规则表单）"
        },

        new("course.manage", "建/改/删课程",
            "维护课程本体",
            "", "/courses",
            Teacher, ["课程"])
        {
            Tier = AiTier.Jump,
            Desc = "去网页端「课程」页新增或编辑课程（影响面覆盖排课与作业；小程序里没有课程管理页）"
        },

        new("course.students", "课程加减学员",
            "把学员加入或移出某门课程",
            "", "/courses",
            Teacher, ["课程", "学员"])
        {
            Tier = AiTier.Jump,
            Desc = "去网页端「课程」页调整学员名单（批量口径不清，容易误加全班；小程序里没有课程管理页）"
        },

        new("student.manage", "建/改/删学员",
            "维护学员档案与微信绑定",
            "", "/students",
            Teacher, ["学员"])
        {
            Tier = AiTier.Jump,
            Anchor = "student",
            Desc = "去网页端「学员」页维护档案（涉及账号绑定，不可逆；小程序里学员页只读）"
        },

        new("homework.assign", "作业指派",
            "把**某一份已经存在的作业**指派给学员（「把上次那份作业派给李四」「这份还没派人」）。"
            + "句子里只有学员名字、没说清是哪份作业的，一律不是这条 —— 那是新建，走 homework.publish",
            "/pages/homework/homework", "/homework",
            Teacher, ["作业", "学员"])
        {
            Tier = AiTier.Jump,
            Resolve = "homework",
            Desc = "去作业页指派学员（一次派多人，属批量动作）"
        },

        new("homework.update", "修改作业",
            "修改作业的标题、内容与截止时间",
            "", "/homework",
            Teacher, ["作业"])
        {
            Tier = AiTier.Jump,
            Resolve = "homework",
            Desc = "去网页端「作业」页修改作业本体（小程序里没有作业编辑表单）"
        },

        new("homework.delete", "删除作业",
            "删除一份作业及其提交记录",
            "", "/homework",
            Teacher, ["作业"])
        {
            Tier = AiTier.Jump,
            Resolve = "homework",
            Desc = "去网页端「作业」页删除（整链软删，没有反向操作；小程序里没有删除入口）"
        },

        new("attendance.qrcode", "生成签到二维码",
            "生成或停用某个课次的签到二维码",
            "/pages/schedule/schedule", "/attendance",
            Teacher, ["课次"])
        {
            Tier = AiTier.Jump,
            Resolve = "schedule",
            Desc = "去课次详情页生成二维码（需要屏幕展示，AI 代生成无意义）"
        },

        new("attendance.qrcode.sign", "扫码签到",
            "用微信扫码完成签到",
            "/pages/scan/scan", "/attendance",
            Student, [])
        {
            Tier = AiTier.Jump,
            Anchor = "scan",
            Desc = "去扫码页签到（需要摄像头，文本意图承载不了）"
        },

        new("profile.update", "改头像/昵称",
            "修改个人资料",
            "/pages/profile-edit/profile-edit", "/dashboard",
            Everyone, ["昵称"])
        {
            Tier = AiTier.Jump,
            Anchor = "profile",
            Desc = "去「修改资料」页改（头像需要文件上传，非文本可表达）"
        }
    ];
}
