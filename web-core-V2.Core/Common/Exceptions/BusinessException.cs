using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Core.Common.Exceptions;

/// <summary>
/// 业务异常：携带业务错误码，最终由统一异常中间件转换为 { code, message, data }
/// </summary>
public sealed class BusinessException : Exception
{
    public int Code { get; }

    public int HttpStatus { get; }

    /// <summary>业务数据（例如排课冲突时的 conflictScheduleId）</summary>
    public new object? Data { get; }

    public BusinessException(int code, string? message = null, int httpStatus = 200, object? data = null)
        : base(message ?? ErrorCode.ToMessage(code))
    {
        Code = code;
        HttpStatus = httpStatus;
        Data = data;
    }

    public BusinessException(string message, int code = ErrorCode.ParamError, int httpStatus = 200)
        : this(code, message, httpStatus)
    {
    }

    public static BusinessException Param(string message) => new(ErrorCode.ParamError, message);

    public static BusinessException NotFound(string message = "数据不存在或无权访问")
        => new(ErrorCode.NotFound, message);

    public static BusinessException Forbidden(string message = "无权限")
        => new(ErrorCode.Forbidden, message, 403);

    public static BusinessException Unauthorized(string message = "未登录")
        => new(ErrorCode.Unauthorized, message, 401);

    public static BusinessException Conflict(long conflictScheduleId, string message = "当前时间段存在课程冲突")
        => new(ErrorCode.ScheduleConflict, message, 200, new { conflictScheduleId });

    public static BusinessException StatusInvalid(string message = "课程状态不允许当前操作")
        => new(ErrorCode.ScheduleStatusInvalid, message);

    public static BusinessException Internal(string message = "系统繁忙，请稍后重试")
        => new(500, message, 500);
}
