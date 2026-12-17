using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.XmasCard.Dto;

namespace web_core_V2.Application.XmasCard;

/// <summary>2026 圣诞许愿树与贺卡分享接口</summary>
public interface IXmasCardAppService
{
    /// <summary>发送 6 位邮箱验证码（60 秒冷却，5 分钟有效）</summary>
    Task<SendXmasCodeOutput> SendCodeAsync([FromBody] SendXmasCodeInput input);

    /// <summary>校验邮箱验证码并登录/更新昵称，签发 30 天 X-Xmas-Token</summary>
    Task<XmasAuthOutput> AuthAsync([FromBody] XmasAuthInput input);

    /// <summary>获取当前已验证圣诞用户信息（校验 X-Xmas-Token）</summary>
    Task<XmasUserDto> GetMeAsync();

    /// <summary>按邮箱精确查询圣诞用户是否存在及历史昵称</summary>
    Task<XmasUserLookupOutput> LookupUserAsync([FromQuery] string? email);

    /// <summary>创建圣诞贺卡并通过腾讯云 SES 发送收卡通知邮件</summary>
    Task<CreateXmasCardOutput> CreateCardAsync([FromBody] CreateXmasCardInput input);

    /// <summary>公开读取圣诞贺卡详情（匿名贺卡严格隐藏寄件人信息）</summary>
    Task<XmasCardDetailOutput> GetCardAsync([FromRoute] string code);
}
