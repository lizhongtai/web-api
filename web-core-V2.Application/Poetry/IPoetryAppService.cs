using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Poetry.Dto;

namespace web_core_V2.Application.Poetry;

/// <summary>每日一句话接口</summary>
public interface IPoetryAppService
{
    /// <summary>获取一句随机「每日一句话」；可传 exclude 避免连续两次返回同一句</summary>
    Task<PoetrySentenceDto> GetRandomAsync([FromQuery] string? exclude, CancellationToken ct);
}
