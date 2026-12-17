using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TencentCloud.Common;
using TencentCloud.Common.Profile;
using TencentCloud.Ses.V20201002;
using TencentCloud.Ses.V20201002.Models;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Options;

namespace web_core_V2.Core.Infrastructure.Email;

/// <summary>
/// 腾讯云 SES 邮件推送服务实现（基于 TencentCloudSDK.Ses V20201002）
/// </summary>
public sealed class TencentSesService(
    IOptionsMonitor<SesOptions> optionsMonitor,
    ILogger<TencentSesService> logger) : ITencentSesService
{
    private const string SesEndpoint = "ses.tencentcloudapi.com";
    private const string VerifyCodeSubject = "【2026 圣诞贺卡】您的登录验证码";
    private const string CardNotifySubject = "你收到了一份 2026 圣诞贺卡祝福";

    public Task SendVerifyCodeAsync(string toEmail, string code, CancellationToken cancellationToken = default)
    {
        var opts = optionsMonitor.CurrentValue;
        var templateData = JsonSerializer.Serialize(new { code });
        return SendTemplateEmailAsync(
            opts,
            toEmail,
            opts.VerifyCodeTemplateId,
            templateData,
            VerifyCodeSubject,
            cancellationToken);
    }

    public Task SendCardNotificationAsync(string toEmail, string senderDisplay, string cardCode, CancellationToken cancellationToken = default)
    {
        var opts = optionsMonitor.CurrentValue;
        var templateData = JsonSerializer.Serialize(new
        {
            sender = senderDisplay,
            cardCode
        });
        return SendTemplateEmailAsync(
            opts,
            toEmail,
            opts.CardNotifyTemplateId,
            templateData,
            CardNotifySubject,
            cancellationToken);
    }

    private async Task SendTemplateEmailAsync(
        SesOptions opts,
        string toEmail,
        ulong templateId,
        string templateData,
        string subject,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(opts.SecretId) || string.IsNullOrWhiteSpace(opts.SecretKey))
        {
            logger.LogError("腾讯云 SES 密钥未配置（TencentSes:SecretId / SecretKey 为空）");
            throw new BusinessException("邮件服务尚未配置完成，请联系管理员");
        }

        if (string.IsNullOrWhiteSpace(opts.FromEmailAddress))
        {
            logger.LogError("腾讯云 SES 发件人地址未配置（TencentSes:FromEmailAddress 为空）");
            throw new BusinessException("邮件服务发件地址未配置，请联系管理员");
        }

        if (templateId == 0)
        {
            logger.LogError("腾讯云 SES 模板 ID 未配置，subject={Subject}", subject);
            throw new BusinessException("邮件模板配置无效，请联系管理员");
        }

        var region = string.IsNullOrWhiteSpace(opts.Region) ? "ap-guangzhou" : opts.Region.Trim();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var cred = new Credential
            {
                SecretId = opts.SecretId.Trim(),
                SecretKey = opts.SecretKey.Trim()
            };

            var clientProfile = new ClientProfile
            {
                HttpProfile = new HttpProfile
                {
                    Endpoint = SesEndpoint,
                    Timeout = 15
                }
            };

            var client = new SesClient(cred, region, clientProfile);
            var req = new SendEmailRequest
            {
                FromEmailAddress = opts.FromEmailAddress.Trim(),
                Destination = [toEmail],
                Subject = subject,
                TriggerType = 1,
                Template = new Template
                {
                    TemplateID = templateId,
                    TemplateData = templateData
                }
            };

            var resp = await client.SendEmail(req);
            logger.LogInformation(
                "腾讯云 SES 邮件发送成功 to={ToEmail} templateId={TemplateId} region={Region} messageId={MessageId} requestId={RequestId}",
                toEmail,
                templateId,
                region,
                resp.MessageId,
                resp.RequestId);
        }
        catch (TencentCloudSDKException ex)
        {
            logger.LogError(
                ex,
                "腾讯云 SES 接口返回错误 to={ToEmail} templateId={TemplateId} region={Region} errorCode={ErrorCode} requestId={RequestId}",
                toEmail,
                templateId,
                region,
                ex.ErrorCode,
                ex.RequestId);

            var friendlyMessage = ex.ErrorCode switch
            {
                "InvalidParameterValue.EmailAddressIsNULL" or "InvalidParameterValue.IllegalEmailAddress" => "收件人邮箱格式无效，请检查后重试",
                "LimitExceeded" or "FailedOperation.FrequencyLimit" => "邮件发送过于频繁，请稍后再试",
                "FailedOperation.EmailAddrInBlacklist" => "该邮箱暂无法接收邮件，请更换其他邮箱重试",
                _ => "邮件发送失败，请稍后重试"
            };
            throw new BusinessException(friendlyMessage);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "腾讯云 SES 邮件发送异常 to={ToEmail} templateId={TemplateId} region={Region}",
                toEmail,
                templateId,
                region);
            throw new BusinessException("邮件服务暂时不可用，请稍后重试");
        }
    }
}
