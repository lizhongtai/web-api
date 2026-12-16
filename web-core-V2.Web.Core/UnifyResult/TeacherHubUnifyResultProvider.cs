using System.Net;
using System.Text.Json;
using Furion.DataValidation;
using Furion.FriendlyException;
using Furion.UnifyResult;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Extensions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Web.Core.UnifyResult;

/// <summary>
/// Furion 规范化结果提供器：严格保持 { code, message, data } 返回契约，
/// 修复 TimeoutException 误映射为 409 冲突的问题（改为 504 GatewayTimeout）。
/// </summary>
[UnifyModel(typeof(ApiResult<>))]
public sealed class TeacherHubUnifyResultProvider : IUnifyResultProvider
{
    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext<TeacherHubUnifyResultProvider>();

    public IActionResult OnAuthorizeException(DefaultHttpContext context, ExceptionMetadata metadata)
    {
        return new JsonResult(new ApiResult
        {
            Code = ErrorCode.Forbidden,
            Message = metadata.Errors?.ToString() ?? "无权限",
            Data = null
        }, JsonDefaults.Options)
        {
            StatusCode = (int)HttpStatusCode.Forbidden
        };
    }

    public IActionResult OnException(ExceptionContext context, ExceptionMetadata metadata)
    {
        var exception = context.Exception;
        int code;
        int httpStatus;
        object? data = null;
        string message;

        switch (exception)
        {
            case BusinessException business:
                code = business.Code;
                httpStatus = business.HttpStatus;
                message = business.Message;
                data = business.Data;
                break;
            case UnauthorizedAccessException unauthorized:
                code = ErrorCode.Forbidden;
                httpStatus = (int)HttpStatusCode.Forbidden;
                message = unauthorized.Message;
                break;
            case ArgumentException argument:
                code = ErrorCode.ParamError;
                httpStatus = (int)HttpStatusCode.BadRequest;
                message = argument.Message;
                break;
            case TimeoutException:
                code = -1;
                httpStatus = (int)HttpStatusCode.GatewayTimeout;
                message = "请求处理超时，请稍后重试";
                break;
            default:
                code = -1;
                httpStatus = (int)HttpStatusCode.InternalServerError;
                var detailMsg = exception.InnerException?.Message ?? exception.Message;
                message = string.IsNullOrWhiteSpace(detailMsg)
                    ? "服务器内部错误"
                    : (detailMsg.Length > 240 ? detailMsg[..240] + "…" : detailMsg);
                break;
        }

        var method = context.HttpContext.Request.Method;
        var path = context.HttpContext.Request.Path;

        if (httpStatus >= 500)
        {
            Log.Error(exception, "服务器异常 {Code} {Method} {Path}", code, method, path);
        }
        else if (exception is BusinessException business)
        {
            var dataPart = string.Empty;
            if (business.Data is not null)
            {
                try
                {
                    dataPart = $" data={JsonSerializer.Serialize(business.Data, JsonDefaults.Options)}";
                }
                catch
                {
                    dataPart = $" data={business.Data}";
                }
            }

            Log.Warning("业务异常 {Code} {Message}{DataPart} {Method} {Path}",
                code, message, dataPart, method, path);
        }
        else
        {
            Log.Warning(exception, "请求异常 {Code} {Message} {Method} {Path}", code, message, method, path);
        }

        return new JsonResult(new ApiResult
        {
            Code = code,
            Message = message,
            Data = data
        }, JsonDefaults.Options)
        {
            StatusCode = httpStatus
        };
    }

    public IActionResult OnSucceeded(ActionExecutedContext context, object data)
    {
        var contentType = context.HttpContext.Response.ContentType;
        if (context.HttpContext.Response.HasStarted
            || (contentType is not null && contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase)))
        {
            return new EmptyResult();
        }

        if (data is ApiResult)
        {
            return new JsonResult(data, JsonDefaults.Options);
        }

        if (data is not null && data.GetType().IsGenericType && data.GetType().GetGenericTypeDefinition() == typeof(ApiResult<>))
        {
            return new JsonResult(data, JsonDefaults.Options);
        }

        return new JsonResult(ApiResult.Ok(data, "success"), JsonDefaults.Options);
    }

    public IActionResult OnValidateFailed(ActionExecutingContext context, ValidationMetadata metadata)
    {
        var message = metadata.Message ?? "参数校验失败";
        if (metadata.ModelState is not null)
        {
            var joined = string.Join("；",
                metadata.ModelState.Values
                    .SelectMany(x => x.Errors)
                    .Select(x => x.ErrorMessage)
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
            if (!string.IsNullOrWhiteSpace(joined))
            {
                message = joined;
            }
        }

        return new JsonResult(new ApiResult
        {
            Code = ErrorCode.ParamError,
            Message = message,
            Data = null
        }, JsonDefaults.Options)
        {
            StatusCode = (int)HttpStatusCode.BadRequest
        };
    }

    public async Task OnResponseStatusCodes(HttpContext context, int statusCode, UnifyResultSettingsOptions unifyResultSettings = null!)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        switch (statusCode)
        {
            case StatusCodes.Status401Unauthorized:
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(JsonSerializer.Serialize(
                    new ApiResult { Code = ErrorCode.Unauthorized, Message = "未登录或 Token 已失效", Data = null },
                    JsonDefaults.Options));
                break;

            case StatusCodes.Status403Forbidden:
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync(JsonSerializer.Serialize(
                    new ApiResult { Code = ErrorCode.Forbidden, Message = "无权限访问", Data = null },
                    JsonDefaults.Options));
                break;
        }
    }
}
