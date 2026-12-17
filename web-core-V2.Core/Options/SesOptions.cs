using Furion.ConfigurableOptions;

namespace web_core_V2.Core.Options;

/// <summary>
/// 腾讯云 SES 邮件推送与 2026 圣诞贺卡鉴权配置（对应 appsettings 中的 "TencentSes" 节点）
/// </summary>
[OptionsSettings("TencentSes")]
public sealed class SesOptions : IConfigurableOptions
{
    public string SecretId { get; set; } = string.Empty;

    public string SecretKey { get; set; } = string.Empty;

    public string Region { get; set; } = "ap-guangzhou";

    public string FromEmailAddress { get; set; } = "2026 圣诞贺卡 <no-reply@mail.grettway.com>";

    public ulong VerifyCodeTemplateId { get; set; } = 75625;

    public ulong CardNotifyTemplateId { get; set; } = 75626;

    public string CardBaseUrl { get; set; } = "https://www.grettway.com/card/";

    /// <summary>
    /// 圣诞贺卡独立 Token（X-Xmas-Token）签名密钥；留空时自动回退至 Jwt:SecretKey
    /// </summary>
    public string TokenSecret { get; set; } = string.Empty;

    /// <summary>
    /// 圣诞贺卡独立 Token 有效期（天），默认 30 天
    /// </summary>
    public int TokenExpireDays { get; set; } = 30;
}
