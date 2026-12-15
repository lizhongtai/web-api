using System.Text.Json;
using System.Text.Json.Serialization;

namespace web_core_V2.Core.Common.Extensions;

/// <summary>
/// 全局 JSON 序列化策略：camelCase，兼容小程序端字段名习惯
/// </summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        // 时间字段统一按 UTC（带 Z）输出，避免前端把朴素时间当本地时间解析（早 8 小时）
        Converters = { new UtcDateTimeJsonConverter() }
    };
}
