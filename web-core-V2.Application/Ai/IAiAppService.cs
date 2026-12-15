using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Ai.Dto;

namespace web_core_V2.Application.Ai;

/// <summary>AI 助手接口（问答 · 代办 · 确认后执行）</summary>
public interface IAiAppService
{
    Task<AiChatResult> ChatAsync([FromBody] AiChatInput input);

    Task<StudentAnalysisResult> StudentAnalysisAsync([FromBody] StudentAnalysisInput input, CancellationToken ct);

    Task ChatStreamAsync([FromBody] AiChatInput input, CancellationToken ct);

    Task<AiCapabilityDto> CapabilitiesAsync();

    Task<List<string>> StartersAsync();

    Task<AiActionReceipt> ConfirmAsync(string ticket, [FromBody] AiConfirmInput input);

    bool Cancel(string ticket, [FromBody] AiConfirmInput input);

    ContentResult Manifest();

    Task<AiUsageSummaryDto> UsageSummaryAsync([FromQuery] DateTime? date);

    Task<List<AiUsageDayDto>> UsageTrendAsync([FromQuery] int days = 7);
}
