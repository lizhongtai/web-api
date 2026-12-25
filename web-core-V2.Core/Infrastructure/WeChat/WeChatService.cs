using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Infrastructure.Redis;
using web_core_V2.Core.Options;

namespace web_core_V2.Core.Infrastructure.WeChat;

public sealed class WeChatSession
{
    public string OpenId { get; set; } = string.Empty;

    public string? UnionId { get; set; }

    public string? SessionKey { get; set; }
}

public sealed record WeChatSubscribeSendResult(
    bool Success,
    int ErrorCode,
    string? ErrorMessage,
    string? TemplateId);

public interface IWeChatService
{
    bool IsConfigured { get; }

    /// <summary>code 换 openid</summary>
    Task<WeChatSession> Code2SessionAsync(string code, CancellationToken cancellationToken = default);

    /// <summary>手机号授权 code 换用户手机号（小程序 open-type="getPhoneNumber"）</summary>
    Task<string> GetPhoneNumberAsync(string phoneCode, CancellationToken cancellationToken = default);

    /// <summary>根据业务模板码解析微信真实订阅模板 ID</summary>
    string? ResolveTemplateId(string templateCode);

    /// <summary>发送订阅消息（必须以订阅授权为前提）</summary>
    Task<bool> SendSubscribeMessageAsync(
        string openId,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null,
        CancellationToken cancellationToken = default);

    /// <summary>发送订阅消息并返回微信原始错误码与结果明细（供自检与排障）</summary>
    Task<WeChatSubscribeSendResult> SendSubscribeMessageDetailedAsync(
        string openId,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null,
        CancellationToken cancellationToken = default);
}

/// <summary>微信订阅消息字段值格式化工具（防 47003 参数校验失败）</summary>
public static class WeChatTemplateValue
{
    /// <summary>thing 类型：最多 20 个字符，不能空</summary>
    public static object Thing(string? raw, string fallback = "无", int maxLen = 20)
    {
        var s = (raw ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        if (string.IsNullOrEmpty(s))
        {
            s = fallback;
        }
        if (s.Length > maxLen)
        {
            s = s[..(maxLen - 1)] + "…";
        }
        return new { value = s };
    }

    /// <summary>time 类型：24 小时制时间，如 2026-12-18 19:00</summary>
    public static object Time(DateTime cnTime) => new { value = cnTime.ToString("yyyy-MM-dd HH:mm") };

    /// <summary>number 类型：纯数字或小数</summary>
    public static object Number(decimal? num) => new { value = (num ?? 0m).ToString("0.##") };

    /// <summary>phrase 类型：5 个以内纯汉字</summary>
    public static object Phrase(string? raw, string fallback = "已完成")
    {
        var chars = (raw ?? string.Empty).Where(c => c >= 0x4E00 && c <= 0x9FFF).Take(5).ToArray();
        var s = chars.Length > 0 ? new string(chars) : fallback;
        return new { value = s };
    }
}

public sealed class WeChatService : IWeChatService
{
    private const string JsCode2SessionUrl =
        "https://api.weixin.qq.com/sns/jscode2session?appid={0}&secret={1}&js_code={2}&grant_type=authorization_code";

    private const string AccessTokenUrl =
        "https://api.weixin.qq.com/cgi-bin/token?grant_type=client_credential&appid={0}&secret={1}";

    private const string SubscribeSendUrl =
        "https://api.weixin.qq.com/cgi-bin/message/subscribe/send?access_token={0}";

    private const string GetPhoneNumberUrl =
        "https://api.weixin.qq.com/wxa/business/getuserphonenumber?access_token={0}";

    private readonly WeChatOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IRedisService _redis;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<WeChatService> _logger;

    public WeChatService(
        IConfiguration configuration,
        IHttpClientFactory httpClientFactory,
        IRedisService redis,
        IHostEnvironment environment,
        ILogger<WeChatService> logger)
    {
        _options = configuration.GetSection("WeChat").Get<WeChatOptions>() ?? new WeChatOptions();
        _httpClientFactory = httpClientFactory;
        _redis = redis;
        _environment = environment;
        _logger = logger;
    }

    public bool IsConfigured =>
        _options.Enabled &&
        !string.IsNullOrWhiteSpace(_options.AppId) &&
        !string.IsNullOrWhiteSpace(_options.AppSecret);

    public async Task<WeChatSession> Code2SessionAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new BusinessException(ErrorCode.WeChatError, "缺少登录 code");
        }

        if (!IsConfigured)
        {
            if (!_environment.IsDevelopment())
            {
                throw new BusinessException(ErrorCode.WeChatError, "微信小程序登录尚未配置，禁止在非开发环境使用模拟登录");
            }

            // 仅开发环境允许使用 code 生成稳定 DEV_ OpenId 联调
            return new WeChatSession
            {
                OpenId = $"DEV_{Sha256(code)[..24]}",
                SessionKey = null
            };
        }

        var client = _httpClientFactory.CreateClient(nameof(WeChatService));
        var url = string.Format(
            JsCode2SessionUrl,
            Uri.EscapeDataString(_options.AppId),
            Uri.EscapeDataString(_options.AppSecret),
            Uri.EscapeDataString(code.Trim()));

        var response = await client.GetFromJsonAsync<JsCode2SessionResponse>(url, cancellationToken);

        if (response is null || string.IsNullOrWhiteSpace(response.OpenId))
        {
            _logger.LogWarning("微信登录失败 errcode={ErrCode} errmsg={ErrMsg}", response?.ErrorCode, response?.ErrorMsg);
            throw new BusinessException(ErrorCode.WeChatError, "微信登录失败，请重试");
        }

        return new WeChatSession
        {
            OpenId = response.OpenId,
            UnionId = response.UnionId,
            SessionKey = response.SessionKey
        };
    }


    public async Task<string> GetPhoneNumberAsync(string phoneCode, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(phoneCode))
        {
            throw new BusinessException(ErrorCode.WeChatError, "缺少微信手机号授权凭证");
        }

        if (!IsConfigured)
        {
            if (_environment.IsDevelopment())
            {
                var trimmed = phoneCode.Trim();
                if (trimmed.StartsWith("DEV_PHONE_", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed["DEV_PHONE_".Length..].Trim();
                }
                if (trimmed.Length == 11 && trimmed.All(char.IsDigit))
                {
                    return trimmed;
                }
            }

            throw new BusinessException(ErrorCode.WeChatError, "微信小程序尚未配置，无法获取微信手机号");
        }

        var accessToken = await GetAccessTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            throw new BusinessException(ErrorCode.WeChatError, "获取微信访问令牌失败，请稍后重试");
        }

        var client = _httpClientFactory.CreateClient(nameof(WeChatService));
        // 微信接口网关拒绝 .NET PostAsJsonAsync 默认的 chunked 传输（缺 Content-Length 会直接返回 HTTP 412），必须使用 StringContent 显式携带 Content-Length
        using var body = new StringContent(
            JsonSerializer.Serialize(new { code = phoneCode.Trim() }),
            Encoding.UTF8,
            "application/json");
        using var response = await client.PostAsync(
            string.Format(GetPhoneNumberUrl, Uri.EscapeDataString(accessToken)),
            body,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogWarning("获取微信手机号 HTTP 失败 status={Status} body={Body}", response.StatusCode, errBody);
            throw new BusinessException(ErrorCode.WeChatError, "获取微信手机号失败，请重试");
        }

        var result = await response.Content.ReadFromJsonAsync<GetPhoneNumberResponse>(cancellationToken: cancellationToken);
        var phone = result?.PhoneInfo?.PurePhoneNumber;
        if (string.IsNullOrWhiteSpace(phone))
        {
            phone = result?.PhoneInfo?.PhoneNumber;
        }

        if (result is null || result.ErrorCode != 0 || string.IsNullOrWhiteSpace(phone))
        {
            _logger.LogWarning("获取微信手机号业务失败 errcode={ErrCode} errmsg={ErrMsg}", result?.ErrorCode, result?.ErrorMsg);
            throw new BusinessException(ErrorCode.WeChatError, "获取微信手机号失败，请重新授权");
        }

        return phone.Trim();
    }

    private static readonly Dictionary<string, string> DefaultTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        [AppConstants.TemplateCode.ScheduleReminder] = "tX97UDM70Wq5_WwgJJ7364s24yinYmGviCUkgthzu6w",
        [AppConstants.TemplateCode.ScheduleChanged] = "tX97UDM70Wq5_WwgJJ7364s24yinYmGviCUkgthzu6w",
        [AppConstants.TemplateCode.ScheduleOvertime] = "tX97UDM70Wq5_WwgJJ7364s24yinYmGviCUkgthzu6w",
        [AppConstants.TemplateCode.HomeworkAssigned] = "73I4OZl3tv1E1dbf8kZcd1a6vgjhubxt8eAIbnG9KQs",
        [AppConstants.TemplateCode.HomeworkReviewed] = "oe6iAU1PUIXqHOz7bdLWdQdQStZCVm07cvGXSjsFj_A",
        [AppConstants.TemplateCode.AttendanceResult] = "J-l5pLIEBHUcOfnJMuoGZpSnT2k1OZ_IlRUauPq7Qk0",
        [AppConstants.TemplateCode.AppUpdate] = "vI8_D1aRY6TzooUsQCxjUn1D1Hyshlw17A4N3aKbOzc"
    };

    public string? ResolveTemplateId(string templateCode)
    {
        if (string.IsNullOrWhiteSpace(templateCode))
        {
            return null;
        }

        if (_options.Templates is not null &&
            _options.Templates.TryGetValue(templateCode, out var configured) &&
            !string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        if (DefaultTemplates.TryGetValue(templateCode, out var fallback) &&
            !string.IsNullOrWhiteSpace(fallback))
        {
            return fallback;
        }

        // 若传入的本身就是微信真实模板 ID（非全大写内部编码），直接透传
        return templateCode.Contains('_') && templateCode == templateCode.ToUpperInvariant()
            ? null
            : templateCode.Trim();
    }

    public async Task<bool> SendSubscribeMessageAsync(
        string openId,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null,
        CancellationToken cancellationToken = default)
    {
        var result = await SendSubscribeMessageDetailedAsync(openId, templateCode, data, page, cancellationToken);
        return result.Success;
    }

    public async Task<WeChatSubscribeSendResult> SendSubscribeMessageDetailedAsync(
        string openId,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null,
        CancellationToken cancellationToken = default)
    {
        var realTemplateId = ResolveTemplateId(templateCode);
        if (string.IsNullOrWhiteSpace(realTemplateId))
        {
            _logger.LogWarning("[微信推送-跳过] 未找到模板映射 templateCode={TemplateCode}", templateCode);
            return new WeChatSubscribeSendResult(false, -1, $"未找到模板映射：{templateCode}", null);
        }

        if (!IsConfigured)
        {
            _logger.LogInformation("[微信推送-跳过/模拟] 未启用 WeChat 配置 template={Template} ({RealId})", templateCode, realTemplateId);
            return new WeChatSubscribeSendResult(true, 0, "开发环境未启用微信配置（已模拟）", realTemplateId);
        }

        if (string.IsNullOrWhiteSpace(openId))
        {
            _logger.LogInformation("[微信推送-跳过] 用户未绑定 OpenId template={Template} ({RealId})", templateCode, realTemplateId);
            return new WeChatSubscribeSendResult(false, -2, "当前用户未绑定微信 OpenId", realTemplateId);
        }

        var tokenCacheKey = $"wechat:access_token:{_options.AppId}";
        var client = _httpClientFactory.CreateClient(nameof(WeChatService));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var accessToken = await GetAccessTokenAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return new WeChatSubscribeSendResult(false, -3, "获取微信 access_token 失败", realTemplateId);
            }

            var payload = new
            {
                touser = openId,
                template_id = realTemplateId,
                page,
                miniprogram_state = string.IsNullOrWhiteSpace(_options.MiniProgramState) ? "formal" : _options.MiniProgramState,
                lang = "zh_CN",
                data
            };

            using var subBody = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json");
            using var response = await client.PostAsync(
                string.Format(SubscribeSendUrl, Uri.EscapeDataString(accessToken)),
                subBody,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(cancellationToken);
                _logger.LogWarning("微信订阅消息 HTTP 失败 template={Template} realId={RealId} status={Status} body={Body}",
                    templateCode, realTemplateId, response.StatusCode, errBody);
                return new WeChatSubscribeSendResult(false, (int)response.StatusCode, $"微信接口 HTTP {(int)response.StatusCode}", realTemplateId);
            }

            var result = await response.Content.ReadFromJsonAsync<WeChatApiResponse>(cancellationToken: cancellationToken);
            if (result is null || result.ErrorCode == 0)
            {
                _logger.LogInformation("微信订阅消息发送成功 template={Template} realId={RealId}", templateCode, realTemplateId);
                return new WeChatSubscribeSendResult(true, 0, "OK", realTemplateId);
            }

            // access_token 失效或过期（40001 / 42001）：清空缓存并刷新重试一次
            if ((result.ErrorCode == 40001 || result.ErrorCode == 42001) && attempt == 0)
            {
                _logger.LogWarning("微信 access_token 失效，清缓存重试 errcode={ErrCode} errmsg={ErrMsg}", result.ErrorCode, result.ErrorMsg);
                await _redis.RemoveAsync(tokenCacheKey);
                continue;
            }

            _logger.LogWarning("微信订阅消息业务失败 template={Template} realId={RealId} errcode={ErrCode} errmsg={ErrMsg}",
                templateCode, realTemplateId, result.ErrorCode, result.ErrorMsg);
            return new WeChatSubscribeSendResult(false, result.ErrorCode, result.ErrorMsg, realTemplateId);
        }

        return new WeChatSubscribeSendResult(false, -4, "微信订阅消息重试后仍失败", realTemplateId);
    }

    private async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"wechat:access_token:{_options.AppId}";
        var cached = await _redis.GetAsync(cacheKey);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var client = _httpClientFactory.CreateClient(nameof(WeChatService));
        var url = string.Format(
            AccessTokenUrl,
            Uri.EscapeDataString(_options.AppId),
            Uri.EscapeDataString(_options.AppSecret));

        var tokenResp = await client.GetFromJsonAsync<AccessTokenResponse>(url, cancellationToken);
        if (tokenResp is null || string.IsNullOrWhiteSpace(tokenResp.AccessToken))
        {
            _logger.LogWarning("获取微信 access_token 失败 errcode={ErrCode} errmsg={ErrMsg}", tokenResp?.ErrorCode, tokenResp?.ErrorMsg);
            return null;
        }

        var ttlSeconds = Math.Max(60, (tokenResp.ExpiresIn > 0 ? tokenResp.ExpiresIn : 7200) - 300);
        await _redis.SetAsync(cacheKey, tokenResp.AccessToken, TimeSpan.FromSeconds(ttlSeconds));
        return tokenResp.AccessToken;
    }

    private static string Sha256(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed class JsCode2SessionResponse
    {
        [JsonPropertyName("openid")] public string? OpenId { get; set; }

        [JsonPropertyName("unionid")] public string? UnionId { get; set; }

        [JsonPropertyName("session_key")] public string? SessionKey { get; set; }

        [JsonPropertyName("errcode")] public int? ErrorCode { get; set; }

        [JsonPropertyName("errmsg")] public string? ErrorMsg { get; set; }
    }

    private sealed class AccessTokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }

        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }

        [JsonPropertyName("errcode")] public int? ErrorCode { get; set; }

        [JsonPropertyName("errmsg")] public string? ErrorMsg { get; set; }
    }


    private sealed class GetPhoneNumberResponse
    {
        [JsonPropertyName("errcode")] public int ErrorCode { get; set; }

        [JsonPropertyName("errmsg")] public string? ErrorMsg { get; set; }

        [JsonPropertyName("phone_info")] public WeChatPhoneInfo? PhoneInfo { get; set; }
    }

    private sealed class WeChatPhoneInfo
    {
        [JsonPropertyName("phoneNumber")] public string? PhoneNumber { get; set; }

        [JsonPropertyName("purePhoneNumber")] public string? PurePhoneNumber { get; set; }

        [JsonPropertyName("countryCode")] public string? CountryCode { get; set; }
    }

    private sealed class WeChatApiResponse
    {
        [JsonPropertyName("errcode")] public int ErrorCode { get; set; }

        [JsonPropertyName("errmsg")] public string? ErrorMsg { get; set; }
    }
}
