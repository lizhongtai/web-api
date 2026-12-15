using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Weather.Dto;

namespace web_core_V2.Application.Weather;

/// <summary>实时天气接口</summary>
public interface IWeatherAppService
{
    /// <summary>实时天气。传 lat+lng（微信定位）优先，否则用 location（城市名/拼音/ID）。</summary>
    Task<WeatherNowDto> GetNowAsync(
        [FromQuery] double? lat,
        [FromQuery] double? lng,
        [FromQuery] string? location);
}
