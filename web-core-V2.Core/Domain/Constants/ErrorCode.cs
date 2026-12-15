using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Constants;

/// <summary>
/// API 错误码（doc 45）
/// </summary>
public static class ErrorCode
{
    public const int Success = 0;

    public const int Unauthorized = 1000;
    public const int TokenExpired = 1001;
    public const int Forbidden = 1002;

    public const int ParamError = 2001;
    public const int NotFound = 2002;
    public const int AlreadyExists = 2003;

    public const int ScheduleConflict = 3001;
    public const int ScheduleStatusInvalid = 3002;
    public const int LeaveStatusInvalid = 3003;
    public const int DuplicateSignIn = 3004;

    public const int HomeworkClosed = 4001;
    public const int HomeworkNotAssigned = 4002;
    public const int HomeworkSubmitted = 4003;

    public const int WeChatError = 5001;
    public const int MessageSendFailed = 5002;
    public const int FileUploadFailed = 5003;

    public static string ToMessage(int code) => code switch
    {
        Success => "成功",
        Unauthorized => "未登录",
        TokenExpired => "Token 已失效",
        Forbidden => "无权限",
        ParamError => "参数错误",
        NotFound => "数据不存在或无权访问",
        AlreadyExists => "数据已存在",
        ScheduleConflict => "当前时间段存在课程冲突",
        ScheduleStatusInvalid => "课程状态不允许当前操作",
        LeaveStatusInvalid => "请假状态不允许当前操作",
        DuplicateSignIn => "请勿重复签到",
        HomeworkClosed => "作业已截止",
        HomeworkNotAssigned => "作业未分配给当前学生",
        HomeworkSubmitted => "作业已提交",
        WeChatError => "微信接口异常",
        MessageSendFailed => "消息发送失败",
        FileUploadFailed => "文件上传失败",
        _ => "系统异常"
    };
}

/// <summary>
/// 参与排课冲突计算的状态集合（doc 9）
/// </summary>
public static class ScheduleConflictStatuses
{
    public static readonly int[] Value =
    [
        (int)ScheduleStatus.Scheduled,
        (int)ScheduleStatus.InProgress
        // ⚠️ 不含 Completed：已完成的课是「过去的事实」，不该继续占用该时段，
        // 否则老师上完课后再排同一时段（加课/补录）会被无端挡下。
    ];
}
