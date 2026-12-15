using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using web_core_V2.Application.Weather.Dto;
using web_core_V2.Core.Common.Exceptions;

namespace web_core_V2.Application.Weather;

/// <summary>
/// 实时天气服务（心知天气代理）。
/// 私钥保存在服务端配置 Weather:SeniverseKey，小程序端只调本接口。
/// </summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class WeatherAppService : IWeatherAppService, IDynamicApiController, IScoped
{
    private const string ApiBase = "https://api.seniverse.com/v3/weather/now.json";
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _httpFactory;
    private readonly IMemoryCache _memoryCache;
    private readonly IConfiguration _config;
    private readonly ILogger<WeatherAppService> _logger;

    public WeatherAppService(
        IHttpClientFactory httpFactory,
        IMemoryCache memoryCache,
        IConfiguration config,
        ILogger<WeatherAppService> logger)
    {
        _httpFactory = httpFactory;
        _memoryCache = memoryCache;
        _config = config;
        _logger = logger;
    }

    private string Key => _config["Weather:SeniverseKey"] ?? string.Empty;

    private string DefaultLocation => _config["Weather:DefaultLocation"] ?? "31.875:120.555";

    private string FallbackLocation => _config["Weather:FallbackLocation"] ?? "苏州";

    /// <summary>实时天气。传 lat+lng（微信定位）优先，否则用 location（城市名/拼音/ID）。</summary>
    [Route("/api/weather/now")]
    [HttpGet]
    public async Task<WeatherNowDto> GetNowAsync(
        [FromQuery] double? lat,
        [FromQuery] double? lng,
        [FromQuery] string? location)
    {
        var explicitLoc = !string.IsNullOrWhiteSpace(location);
        var hasCoord = lat.HasValue && lng.HasValue;

        if (explicitLoc || hasCoord)
        {
            var loc = explicitLoc
                ? location!.Trim()
                : Math.Round(lat!.Value, 2).ToString(CultureInfo.InvariantCulture) + ":" +
                  Math.Round(lng!.Value, 2).ToString(CultureInfo.InvariantCulture);
            try
            {
                return await QueryAsync(loc);
            }
            catch (BusinessException ex)
            {
                _logger.LogWarning("地点 {Loc} 查询失败：{Msg}，改用默认链", loc, ex.Message);
            }
        }

        try
        {
            return await QueryAsync(DefaultLocation);
        }
        catch (BusinessException ex)
        {
            _logger.LogWarning("默认地点天气失败：{Msg}，改用兜底城市 {City}", ex.Message, FallbackLocation);
            return await QueryAsync(FallbackLocation);
        }
    }

    private async Task<WeatherNowDto> QueryAsync(string loc)
    {
        var cacheKey = $"weather:now:{loc}";
        if (_memoryCache.TryGetValue(cacheKey, out WeatherNowDto? hit) && hit is not null)
        {
            return hit;
        }

        if (string.IsNullOrWhiteSpace(Key))
        {
            throw new BusinessException("天气服务未配置密钥");
        }

        var url = $"{ApiBase}?key={Uri.EscapeDataString(Key)}&location={Uri.EscapeDataString(loc)}&language=zh-Hans&unit=c";
        var client = _httpFactory.CreateClient(nameof(WeatherAppService));

        HttpResponseMessage resp;
        try
        {
            resp = await client.GetAsync(url);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "天气请求网络失败 location={Loc}", loc);
            throw new BusinessException("天气服务网络异常，请稍后重试");
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var code = (int)resp.StatusCode;
                _logger.LogWarning("天气接口返回 {Code} location={Loc}", code, loc);
                throw new BusinessException(code switch
                {
                    401 or 403 => "天气服务拒绝请求（密钥或城市无效）",
                    404 => "未找到该城市",
                    429 => "天气请求过于频繁，请稍后重试",
                    _ => "天气服务暂不可用（" + code + "）"
                });
            }

            await using var stream = await resp.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                results.GetArrayLength() == 0)
            {
                throw new BusinessException("天气服务返回数据异常");
            }

            var first = results[0];
            var city = first.TryGetProperty("location", out var locEl) &&
                       locEl.TryGetProperty("name", out var nameEl)
                ? nameEl.GetString() ?? string.Empty
                : string.Empty;
            var nowEl = first.TryGetProperty("now", out var n) ? n : default;
            var text = nowEl.ValueKind == JsonValueKind.Object && nowEl.TryGetProperty("text", out var t)
                ? t.GetString() ?? string.Empty
                : string.Empty;
            var temp = nowEl.ValueKind == JsonValueKind.Object && nowEl.TryGetProperty("temperature", out var tp)
                ? tp.GetString() ?? string.Empty
                : string.Empty;

            var dto = new WeatherNowDto { City = city, Text = text, Temperature = temp };
            _memoryCache.Set(cacheKey, dto, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = Ttl,
                Size = 1
            });
            return dto;
        }
    }
}
