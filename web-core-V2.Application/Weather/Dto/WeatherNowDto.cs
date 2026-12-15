namespace web_core_V2.Application.Weather.Dto;

/// <summary>实时天气 DTO（心知天气 v3 → 精简字段）</summary>
public sealed class WeatherNowDto
{
    /// <summary>地级市名（如「苏州」）</summary>
    public string City { get; set; } = string.Empty;

    /// <summary>天气现象（晴 / 多云 / 小雨 …）</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>温度（摄氏度）</summary>
    public string Temperature { get; set; } = string.Empty;
}
