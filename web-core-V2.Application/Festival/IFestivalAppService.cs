using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Festival.Dto;

namespace web_core_V2.Application.Festival;

/// <summary>节日彩蛋与开屏祝福配置接口</summary>
public interface IFestivalAppService
{
    Task<NewYear2027GreetingDto> GetNewYear2027GreetingAsync();

    Task<NewYear2027GreetingDto> UpdateNewYear2027GreetingAsync([FromBody] UpdateNewYear2027GreetingInput input);
}
