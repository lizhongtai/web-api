using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Poetry.Dto;

namespace web_core_V2.Application.Poetry;

/// <summary>
/// 每日一句话代理（转发 Hitokoto 一言 https://v1.hitokoto.cn/?c=f&amp;encode=json）
/// 禁用响应缓存并带防重逻辑，确保每次「换一句」都能拿到新鲜内容。
/// </summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class PoetryAppService : IPoetryAppService, IDynamicApiController, IScoped
{
    private const string UpstreamBase = "https://v1.hitokoto.cn/?c=d&encode=json";

    private static readonly PoetrySentenceDto[] Fallbacks =
    [
        new("慢慢来，谁还没有一个努力的过程。", "", "每日一句", "每日一句", "一言"),
        new("把今天过好，明天自然会顺着光走来。", "", "手账拾光", "每日一句", "一言"),
        new("所有的美好，都在认真生活的路途中。", "", "每日一句", "每日一句", "一言"),
        new("不必慌张，花有花期，人有时运。", "", "每日一句", "每日一句", "一言"),
        new("保持热爱，奔赴下一场山海。", "", "网络", "每日一句", "一言"),
        new("哪怕微光点点，也能照亮脚下的路。", "", "每日一句", "每日一句", "一言"),
        new("心有所期，忙而不茫。", "", "每日一句", "每日一句", "一言"),
        new("认真讲好每一堂课，本身就是最温柔的坚持。", "", "手账拾光", "每日一句", "一言"),
        new("日子是自己的，温柔一点，再勇敢一点。", "", "每日一句", "每日一句", "一言"),
        new("你走过的每一步，都在悄悄开花。", "", "手账拾光", "每日一句", "一言")
    ];

    private readonly IHttpClientFactory _httpClientFactory;

    public PoetryAppService(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>获取一句随机「每日一句话」；可传 exclude 避免连续两次返回同一句</summary>
    [Route("/api/poetry/random")]
    [HttpGet]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<PoetrySentenceDto> GetRandomAsync([FromQuery] string? exclude, CancellationToken ct)
    {
        App.HttpContext.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        var client = _httpClientFactory.CreateClient("PoetryProxy");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var url = $"{UpstreamBase}&_t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{attempt}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.CacheControl = new global::System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                using var resp = await client.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        var text = root.TryGetProperty("hitokoto", out var h) ? h.GetString()?.Trim() : null;
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            if (!string.IsNullOrWhiteSpace(exclude) && text == exclude.Trim() && attempt == 0)
                            {
                                continue;
                            }

                            var fromWho = root.TryGetProperty("from_who", out var fw) && fw.ValueKind == JsonValueKind.String
                                ? fw.GetString()?.Trim()
                                : "";
                            var from = root.TryGetProperty("from", out var fr) && fr.ValueKind == JsonValueKind.String
                                ? fr.GetString()?.Trim()
                                : "";
                            return new PoetrySentenceDto(
                                text,
                                fromWho ?? "",
                                from ?? "",
                                "每日一句",
                                "一言");
                        }
                    }
                }
            }
            catch
            {
                break;
            }
        }

        var pool = string.IsNullOrWhiteSpace(exclude)
            ? Fallbacks
            : Fallbacks.Where(x => x.Sentence != exclude.Trim()).ToArray();
        if (pool.Length == 0) pool = Fallbacks;
        return pool[global::System.Random.Shared.Next(pool.Length)];
    }
}
