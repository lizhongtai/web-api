using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;

namespace web_core_V2.Web.Core.Middleware;

/// <summary>
/// HTTP 请求 / 响应日志中间件（支持敏感 JSON 字段脱敏，并自动跳过 SSE、文件上传与二进制下载响应）。
/// </summary>
public sealed class RequestResponseLoggingMiddleware(RequestDelegate next, IConfiguration configuration)
{
    private static readonly Serilog.ILogger HttpLog = Serilog.Log.ForContext("SourceContext", "HttpLog");

    private static readonly string[] SkipSegments =
    [
        "/swagger",
        "/hangfire",
        "/uploads",
        "/notificationHub",
        "/health",
        "/favicon.ico"
    ];

    private static readonly string[] StreamSegments =
    [
        "/api/ai/chat/stream",
        "/api/export/download"
    ];

    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Cookie",
        "Set-Cookie"
    };

    private static readonly HashSet<string> SensitiveBodyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "password",
        "oldPassword",
        "newPassword",
        "confirmPassword",
        "refreshToken",
        "accessToken",
        "token",
        "secret",
        "secretKey",
        "apiKey",
        "appSecret"
    };

    private const int MaxBodyLength = 4096;

    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    public async Task InvokeAsync(HttpContext context)
    {
        if (!configuration.GetValue("HttpLog:Enabled", false) || ShouldSkip(context))
        {
            await next(context);
            return;
        }

        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "/";
        var query = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : string.Empty;
        var url = $"{context.Request.Scheme}://{context.Request.Host}{path}{query}";

        context.Request.EnableBuffering();
        var requestBody = await ReadBodyAsync(context.Request.Body);

        var requestBlock =
            $">>> HTTP {method} {path}{query}{Environment.NewLine}" +
            $"URL:   {url}{Environment.NewLine}" +
            $"请求头:{FormatHeaders(context.Request.Headers)}{Environment.NewLine}" +
            $"请求体:{FormatBody(requestBody)}";

        HttpLog.Information("{RequestBlock}", requestBlock);

        var stopwatch = Stopwatch.StartNew();
        var originalBody = context.Response.Body;
        await using var responseBuffer = new MemoryStream();
        context.Response.Body = responseBuffer;

        try
        {
            await next(context);
            stopwatch.Stop();

            responseBuffer.Position = 0;
            var isBinaryResponse = IsBinaryContentType(context.Response.ContentType);
            var responseSummary = isBinaryResponse
                ? $" （二进制响应，已跳过正文，大小 {responseBuffer.Length} bytes）"
                : FormatBody(await ReadStreamAsync(responseBuffer));

            responseBuffer.Position = 0;
            await responseBuffer.CopyToAsync(originalBody, context.RequestAborted);

            var responseBlock =
                $"<<< HTTP {context.Response.StatusCode} {method} {path} ({stopwatch.Elapsed.TotalMilliseconds:0} ms){Environment.NewLine}" +
                $"响应数据:{responseSummary}";

            HttpLog.Information("{ResponseBlock}", responseBlock);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    private static bool ShouldSkip(HttpContext context)
    {
        var path = context.Request.Path;

        foreach (var segment in SkipSegments)
        {
            if (path.StartsWithSegments(segment))
            {
                return true;
            }
        }

        foreach (var segment in StreamSegments)
        {
            if (path.StartsWithSegments(segment))
            {
                return true;
            }
        }

        var contentType = context.Request.ContentType ?? string.Empty;
        return contentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBinaryContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        return contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("text/csv", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/zip", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatHeaders(IHeaderDictionary headers)
    {
        if (headers.Count == 0)
        {
            return " （无）";
        }

        var builder = new StringBuilder();
        foreach (var header in headers)
        {
            var value = SensitiveHeaders.Contains(header.Key)
                ? MaskSensitiveValue(header.Key, header.Value.ToString())
                : header.Value.ToString();
            builder.AppendLine().Append("  ").Append(header.Key).Append(": ").Append(value);
        }

        return builder.ToString();
    }

    private static string MaskSensitiveValue(string name, string value)
    {
        if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
        {
            var spaceIndex = value.IndexOf(' ');
            return spaceIndex > 0 ? $"{value[..spaceIndex]} ***" : "***";
        }

        return "***";
    }

    private static string FormatBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return " （无）";
        }

        var sanitized = TrySanitizeAndPrettyJson(body) ?? body;
        return Environment.NewLine + Truncate(sanitized);
    }

    private static string? TrySanitizeAndPrettyJson(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(trimmed);
            if (node is null)
            {
                return null;
            }

            MaskSensitiveJsonNodes(node);
            return node.ToJsonString(IndentedOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void MaskSensitiveJsonNodes(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (SensitiveBodyFields.Contains(key))
                    {
                        obj[key] = "***";
                    }
                    else if (obj[key] is { } child)
                    {
                        MaskSensitiveJsonNodes(child);
                    }
                }
                break;
            case JsonArray arr:
                foreach (var item in arr)
                {
                    if (item is not null)
                    {
                        MaskSensitiveJsonNodes(item);
                    }
                }
                break;
        }
    }

    private static async Task<string> ReadBodyAsync(Stream body)
    {
        if (!body.CanRead)
        {
            return string.Empty;
        }

        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024, leaveOpen: true);

        var buffer = new char[MaxBodyLength * 16 + 1];
        var read = await reader.ReadAsync(buffer, 0, buffer.Length);
        body.Position = 0;

        return new string(buffer, 0, read);
    }

    private static async Task<string> ReadStreamAsync(Stream stream)
    {
        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024, leaveOpen: true);

        var buffer = new char[MaxBodyLength + 1];
        var read = await reader.ReadAsync(buffer, 0, buffer.Length);
        return new string(buffer, 0, read);
    }

    private static string Truncate(string text)
        => text.Length > MaxBodyLength
            ? $"{text[..MaxBodyLength]}…（截断，共超过 {MaxBodyLength} 字符）"
            : text;
}
