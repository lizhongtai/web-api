using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Auth.Dto;

namespace web_core_V2.Application.Auth;

/// <summary>登录与鉴权接口（doc 23）</summary>
public interface IAuthAppService
{
    Task<LoginResultDto> WechatLoginAsync([FromBody] WechatLoginInput input);

    Task<LoginResultDto> AccountLoginAsync([FromBody] AccountLoginInput input);

    Task<LoginResultDto> RefreshAsync([FromBody] RefreshTokenInput input);

    Task LogoutAsync([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] LogoutInput? input = null);

    Task<CurrentUserDto> GetMeAsync();

    Task<CurrentUserDto> UpdateProfileAsync([FromBody] ProfileUpdateInput input);

    Task<bool> ChangePasswordAsync([FromBody] ChangePasswordInput input);
}
