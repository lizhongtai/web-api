namespace web_core_V2.Core.Infrastructure.Email;

/// <summary>
/// 腾讯云 SES 邮件推送服务（用于 2026 圣诞贺卡验证码与收卡通知）
/// </summary>
public interface ITencentSesService
{
    /// <summary>发送 6 位邮箱登录验证码</summary>
    Task SendVerifyCodeAsync(string toEmail, string code, CancellationToken cancellationToken = default);

    /// <summary>发送圣诞贺卡收到通知邮件</summary>
    Task SendCardNotificationAsync(string toEmail, string senderDisplay, string cardCode, CancellationToken cancellationToken = default);
}
