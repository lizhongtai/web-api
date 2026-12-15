using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Web.Core.Filters;

/// <summary>
/// 操作日志过滤器：兼容 ApiResult 与泛型 ApiResult&lt;T&gt;，
/// 自动捕获脱敏后的请求参数 JSON（写入 OldValue）与响应结果 JSON（写入 NewValue），便于审计日志详情完整查看。
/// </summary>
public sealed class OperationLogFilter(IOperationLogWriter writer) : IAsyncActionFilter
{
    private const int MaxJsonLength = 16000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private static readonly string[] SensitiveKeys =
    [
        "password", "oldpassword", "newpassword", "confirmpassword",
        "passwordhash", "token", "accesstoken", "refreshtoken", "secret", "apikey"
    ];

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var attribute = context.Filters.OfType<OperationLogAttribute>().LastOrDefault();
        if (attribute is null)
        {
            await next();
            return;
        }

        var requestJson = SerializeRequestArgs(context);
        var executed = await next();

        var result = true;
        string? errorMessage = null;
        object? rawResult = (executed.Result as ObjectResult)?.Value;
        object? payload = rawResult;

        if (executed.Exception is { } exception)
        {
            result = false;
            errorMessage = exception.Message;
        }
        else if (payload is ApiResult api)
        {
            if (api.Code != 0)
            {
                result = false;
                errorMessage = api.Message;
            }

            payload = api.Data;
        }
        else if (payload is not null &&
                 payload.GetType().IsGenericType &&
                 payload.GetType().GetGenericTypeDefinition() == typeof(ApiResult<>))
        {
            var codeProp = payload.GetType().GetProperty("Code");
            var msgProp = payload.GetType().GetProperty("Message");
            var dataProp = payload.GetType().GetProperty("Data");
            if (codeProp?.GetValue(payload) is int code && code != 0)
            {
                result = false;
                errorMessage = msgProp?.GetValue(payload)?.ToString();
            }

            payload = dataProp?.GetValue(payload);
        }

        var businessId = ExtractBusinessId(payload);
        var responseJson = SerializeResponse(result, payload, errorMessage);

        await writer.WriteAsync(
            CurrentUser.TenantId,
            CurrentUser.UserId,
            attribute.Module,
            attribute.Action,
            businessType: attribute.Module,
            businessId: businessId,
            oldValue: requestJson,
            newValue: responseJson,
            result: result,
            errorMessage: errorMessage);
    }

    private static string? SerializeRequestArgs(ActionExecutingContext context)
    {
        try
        {
            var map = new Dictionary<string, object?>();
            foreach (var (key, val) in context.ActionArguments)
            {
                if (val is CancellationToken or HttpContext or HttpRequest or HttpResponse or Stream)
                {
                    continue;
                }
                if (val is IFormFile file)
                {
                    map[key] = new { file.FileName, file.Length, file.ContentType };
                    continue;
                }
                if (val is IEnumerable<IFormFile> files)
                {
                    map[key] = files.Select(f => new { f.FileName, f.Length, f.ContentType }).ToList();
                    continue;
                }
                map[key] = val;
            }

            if (map.Count == 0 && context.HttpContext.Request.Query.Count > 0)
            {
                foreach (var q in context.HttpContext.Request.Query)
                {
                    map[q.Key] = q.Value.ToString();
                }
            }

            if (map.Count == 0)
            {
                return null;
            }

            // 单参数直接展开对象，阅读更直观
            object target = map.Count == 1 ? map.Values.First() ?? map : map;
            return SanitizeAndTruncate(target);
        }
        catch
        {
            return null;
        }
    }

    private static string? SerializeResponse(bool success, object? payload, string? errorMessage)
    {
        try
        {
            var envelope = new Dictionary<string, object?>
            {
                ["success"] = success,
                ["data"] = payload
            };
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                envelope["error"] = errorMessage;
            }
            return SanitizeAndTruncate(envelope);
        }
        catch
        {
            return null;
        }
    }

    private static string? SanitizeAndTruncate(object? obj)
    {
        if (obj is null) return null;
        var raw = JsonSerializer.Serialize(obj, JsonOpts);
        try
        {
            var node = JsonNode.Parse(raw);
            if (node is not null)
            {
                MaskSensitive(node);
                raw = node.ToJsonString(JsonOpts);
            }
        }
        catch
        {
            // ignore node parse fallback
        }
        return raw.Length > MaxJsonLength ? raw[..MaxJsonLength] + "..." : raw;
    }

    private static void MaskSensitive(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(kv => kv.Key).ToList())
            {
                if (SensitiveKeys.Any(s => key.Contains(s, StringComparison.OrdinalIgnoreCase)))
                {
                    obj[key] = "***";
                }
                else if (obj[key] is JsonNode child)
                {
                    MaskSensitive(child);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not null)
                {
                    MaskSensitive(item);
                }
            }
        }
    }

    private static long? ExtractBusinessId(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is long id)
        {
            return id;
        }

        if (value is int intId)
        {
            return intId;
        }

        var idProp = value.GetType().GetProperty("Id");
        return idProp?.GetValue(value) switch
        {
            long propLong => propLong,
            int propInt => propInt,
            _ => null
        };
    }
}
