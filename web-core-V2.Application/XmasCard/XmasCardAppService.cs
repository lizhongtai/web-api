using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Furion.DependencyInjection;
using Furion.DynamicApiController;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using web_core_V2.Application.XmasCard.Dto;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Infrastructure.Email;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Options;

namespace web_core_V2.Application.XmasCard;

/// <summary>
/// 2026 圣诞许愿树与贺卡分享服务（独立邮箱验证 + HMAC-SHA256 X-Xmas-Token 体系）
/// </summary>
[ApiDescriptionSettings("Default")]
[AllowAnonymous]
public sealed class XmasCardAppService(
    IRepository<XmasUser> userRepo,
    IRepository<Core.Domain.Entities.XmasCard> cardRepo,
    ITencentSesService sesService,
    IMemoryCache memoryCache,
    IOptionsMonitor<SesOptions> sesOptionsMonitor,
    IConfiguration configuration,
    IHttpContextAccessor httpContextAccessor,
    ILogger<XmasCardAppService> logger) : IXmasCardAppService, IDynamicApiController, IScoped
{
    private const string TokenHeaderName = "X-Xmas-Token";
    private const int CooldownSeconds = 60;
    private const int CodeExpireMinutes = 5;
    private const int MaxVerifyAttempts = 5;
    private const int CardCodeLength = 10;
    private const string CardCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    private static readonly JsonSerializerOptions TokenJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>发送 6 位邮箱登录验证码</summary>
    [HttpPost]
    [AllowAnonymous]
    [Route("/api/xmas/send-code")]
    public async Task<SendXmasCodeOutput> SendCodeAsync([FromBody] SendXmasCodeInput input)
    {
        var email = NormalizeAndValidateEmail(input?.Email, "请输入有效的邮箱地址");

        var cooldownKey = BuildCooldownKey(email);
        if (memoryCache.TryGetValue(cooldownKey, out _))
        {
            throw BusinessException.Param($"验证码发送过于频繁，请 {CooldownSeconds} 秒后再试");
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

        await sesService.SendVerifyCodeAsync(email, code);

        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(CodeExpireMinutes);
        memoryCache.Set(
            BuildCodeKey(email),
            new VerifyCodeEntry(code, 0, expiresAt),
            new MemoryCacheEntryOptions
            {
                AbsoluteExpiration = expiresAt,
                Size = 1
            });

        memoryCache.Set(
            cooldownKey,
            true,
            new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(CooldownSeconds),
                Size = 1
            });

        logger.LogInformation("圣诞贺卡验证码已发送 email={Email}", email);

        return new SendXmasCodeOutput
        {
            CooldownSeconds = CooldownSeconds,
            Message = "验证码已发送至邮箱"
        };
    }

    /// <summary>校验邮箱验证码并登录/注册，签发 30 天 X-Xmas-Token</summary>
    [HttpPost]
    [AllowAnonymous]
    [Route("/api/xmas/auth")]
    public async Task<XmasAuthOutput> AuthAsync([FromBody] XmasAuthInput input)
    {
        if (input is null)
        {
            throw BusinessException.Param("请求参数不能为空");
        }

        var email = NormalizeAndValidateEmail(input.Email, "请输入有效的邮箱地址");
        var name = (input.Name ?? string.Empty).Trim();
        if (name.Length is < 1 or > 20)
        {
            throw BusinessException.Param("昵称长度需在 1 到 20 个字符之间");
        }

        var code = (input.Code ?? string.Empty).Trim();
        if (code.Length != 6 || !code.All(char.IsDigit))
        {
            throw BusinessException.Param("请输入 6 位数字验证码");
        }

        var codeKey = BuildCodeKey(email);
        if (!memoryCache.TryGetValue(codeKey, out VerifyCodeEntry? entry) || entry is null)
        {
            throw BusinessException.Param("验证码已过期或不存在，请重新获取");
        }

        if (entry.Attempts >= MaxVerifyAttempts)
        {
            memoryCache.Remove(codeKey);
            throw BusinessException.Param("验证码错误次数过多，请重新获取");
        }

        if (!FixedTimeEqualsString(entry.Code, code))
        {
            var nextAttempts = entry.Attempts + 1;
            if (nextAttempts >= MaxVerifyAttempts)
            {
                memoryCache.Remove(codeKey);
                throw BusinessException.Param("验证码错误次数过多，请重新获取");
            }

            memoryCache.Set(
                codeKey,
                entry with { Attempts = nextAttempts },
                new MemoryCacheEntryOptions
                {
                    AbsoluteExpiration = entry.ExpiresAt,
                    Size = 1
                });

            throw BusinessException.Param("验证码不正确，请重新输入");
        }

        memoryCache.Remove(codeKey);

        var now = DateTime.UtcNow;
        var user = await userRepo.FirstOrDefaultAsync(x => x.Email == email);
        if (user is null)
        {
            user = new XmasUser
            {
                TenantId = 0,
                Email = email,
                Name = name,
                IsDeleted = false,
                CreatedTime = now
            };
            user.Id = await userRepo.InsertReturnIdentityAsync(user);
        }
        else if (!string.Equals(user.Name, name, StringComparison.Ordinal))
        {
            user.Name = name;
            user.UpdatedTime = now;
            await userRepo.Updateable()
                .SetColumns(x => new XmasUser { Name = name, UpdatedTime = now })
                .Where(x => x.Id == user.Id)
                .ExecuteCommandAsync();
        }

        var token = IssueToken(user);

        return new XmasAuthOutput
        {
            Token = token,
            User = new XmasUserDto
            {
                Id = user.Id,
                Email = user.Email,
                Name = user.Name
            }
        };
    }

    /// <summary>获取当前已验证圣诞用户信息</summary>
    [HttpGet]
    [AllowAnonymous]
    [Route("/api/xmas/me")]
    public async Task<XmasUserDto> GetMeAsync()
    {
        var user = await RequireAuthenticatedUserAsync();
        return new XmasUserDto
        {
            Id = user.Id,
            Email = user.Email,
            Name = user.Name
        };
    }

    /// <summary>按邮箱精确查询圣诞用户是否存在及昵称</summary>
    [HttpGet]
    [AllowAnonymous]
    [Route("/api/xmas/users/lookup")]
    public async Task<XmasUserLookupOutput> LookupUserAsync([FromQuery] string? email)
    {
        var normalized = (email ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > 128 || !IsValidEmail(normalized))
        {
            return new XmasUserLookupOutput { Exists = false, Name = null };
        }

        var user = await userRepo.AsQueryable()
            .Where(x => x.Email == normalized)
            .Select(x => new { x.Name })
            .FirstAsync();

        if (user is null)
        {
            return new XmasUserLookupOutput { Exists = false, Name = null };
        }

        return new XmasUserLookupOutput
        {
            Exists = true,
            Name = user.Name
        };
    }

    /// <summary>创建圣诞贺卡并发送收卡通知邮件</summary>
    [HttpPost]
    [AllowAnonymous]
    [Route("/api/xmas/cards")]
    public async Task<CreateXmasCardOutput> CreateCardAsync([FromBody] CreateXmasCardInput input)
    {
        var sender = await RequireAuthenticatedUserAsync();

        if (input is null)
        {
            throw BusinessException.Param("请求参数不能为空");
        }

        var recipientEmail = NormalizeAndValidateEmail(input.RecipientEmail, "请输入有效的收件人邮箱地址");
        if (string.Equals(recipientEmail, sender.Email, StringComparison.OrdinalIgnoreCase))
        {
            throw BusinessException.Param("不能将圣诞贺卡分享给自己，请填写好友的邮箱");
        }

        if (input.TreeIndex is < 0 or > 23)
        {
            throw BusinessException.Param("圣诞树编号必须在 0 到 23 之间");
        }

        var wishText = (input.WishText ?? string.Empty).Trim();
        if (wishText.Length is < 1 or > 20)
        {
            throw BusinessException.Param("祝福语长度需在 1 到 20 个字符之间");
        }

        var cardCode = await GenerateUniqueCardCodeAsync();
        var now = DateTime.UtcNow;

        var card = new Core.Domain.Entities.XmasCard
        {
            TenantId = 0,
            Code = cardCode,
            SenderUserId = sender.Id,
            RecipientEmail = recipientEmail,
            TreeIndex = input.TreeIndex,
            WishText = wishText,
            IsAnonymous = input.IsAnonymous,
            IsDeleted = false,
            CreatedTime = now
        };

        card.Id = await cardRepo.InsertReturnIdentityAsync(card);

        var senderDisplay = card.IsAnonymous ? "一位神秘朋友" : sender.Name;
        await sesService.SendCardNotificationAsync(recipientEmail, senderDisplay, card.Code);

        var baseUrl = sesOptionsMonitor.CurrentValue.CardBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            baseUrl = "https://www.grettway.com/card/";
        }

        var shareUrl = $"{baseUrl.TrimEnd('/')}/{card.Code}";

        return new CreateXmasCardOutput
        {
            Code = card.Code,
            ShareUrl = shareUrl,
            IsAnonymous = card.IsAnonymous
        };
    }

    /// <summary>公开查看圣诞贺卡详情（匿名贺卡严格隐藏寄件人姓名与邮箱）</summary>
    [HttpGet]
    [AllowAnonymous]
    [Route("/api/xmas/cards/{code}")]
    public async Task<XmasCardDetailOutput> GetCardAsync([FromRoute] string code)
    {
        var trimmedCode = (code ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedCode) || trimmedCode.Length > 24)
        {
            throw new BusinessException(ErrorCode.NotFound, "贺卡不存在或已失效", StatusCodes.Status404NotFound);
        }

        var card = await cardRepo.FirstOrDefaultAsync(x => x.Code == trimmedCode);
        if (card is null)
        {
            throw new BusinessException(ErrorCode.NotFound, "贺卡不存在或已失效", StatusCodes.Status404NotFound);
        }

        string? senderName = null;
        string? senderEmail = null;

        // 严格隐私保护：匿名贺卡绝不返回寄件人姓名或邮箱
        if (!card.IsAnonymous)
        {
            var sender = await userRepo.GetByIdAsync(card.SenderUserId);
            if (sender is not null && !sender.IsDeleted)
            {
                senderName = sender.Name;
                senderEmail = sender.Email;
            }
        }

        return new XmasCardDetailOutput
        {
            Code = card.Code,
            TreeIndex = card.TreeIndex,
            WishText = card.WishText,
            IsAnonymous = card.IsAnonymous,
            SenderName = senderName,
            SenderEmail = senderEmail,
            CreatedAt = DateTime.SpecifyKind(card.CreatedTime, DateTimeKind.Utc)
        };
    }

    private async Task<XmasUser> RequireAuthenticatedUserAsync()
    {
        var httpContext = httpContextAccessor.HttpContext;
        var token = httpContext?.Request.Headers[TokenHeaderName].FirstOrDefault();

        if (string.IsNullOrWhiteSpace(token))
        {
            throw BusinessException.Unauthorized("请先完成邮箱验证登录");
        }

        var payload = VerifyToken(token.Trim());
        if (payload is null || payload.Uid <= 0)
        {
            throw BusinessException.Unauthorized("登录凭证无效或已过期，请重新验证邮箱");
        }

        var user = await userRepo.GetByIdAsync(payload.Uid);
        if (user is null || user.IsDeleted)
        {
            throw BusinessException.Unauthorized("账号不存在或已失效，请重新验证邮箱");
        }

        return user;
    }

    private string IssueToken(XmasUser user)
    {
        var opts = sesOptionsMonitor.CurrentValue;
        var expireDays = opts.TokenExpireDays > 0 ? opts.TokenExpireDays : 30;
        var payload = new XmasTokenPayload
        {
            Uid = user.Id,
            Email = user.Email,
            Name = user.Name,
            Exp = DateTimeOffset.UtcNow.AddDays(expireDays).ToUnixTimeSeconds()
        };

        var payloadJson = JsonSerializer.Serialize(payload, TokenJsonOptions);
        var payloadPart = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        var sigBytes = ComputeHmacSha256(payloadPart);
        var sigPart = Base64UrlEncode(sigBytes);
        return $"{payloadPart}.{sigPart}";
    }

    private XmasTokenPayload? VerifyToken(string token)
    {
        var dotIndex = token.IndexOf('.');
        if (dotIndex <= 0 || dotIndex >= token.Length - 1 || token.IndexOf('.', dotIndex + 1) >= 0)
        {
            return null;
        }

        var payloadPart = token[..dotIndex];
        var sigPart = token[(dotIndex + 1)..];

        try
        {
            var providedSig = Base64UrlDecode(sigPart);
            var expectedSig = ComputeHmacSha256(payloadPart);
            if (providedSig.Length != expectedSig.Length ||
                !CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            {
                return null;
            }

            var payloadBytes = Base64UrlDecode(payloadPart);
            var payload = JsonSerializer.Deserialize<XmasTokenPayload>(payloadBytes, TokenJsonOptions);
            if (payload is null)
            {
                return null;
            }

            if (payload.Exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                return null;
            }

            return payload;
        }
        catch
        {
            return null;
        }
    }

    private byte[] ComputeHmacSha256(string payloadPart)
    {
        var secret = ResolveTokenSecret();
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(payloadPart));
    }

    private string ResolveTokenSecret()
    {
        var tokenSecret = sesOptionsMonitor.CurrentValue.TokenSecret;
        if (!string.IsNullOrWhiteSpace(tokenSecret))
        {
            return tokenSecret.Trim();
        }

        var jwtSecret = configuration["Jwt:SecretKey"];
        if (!string.IsNullOrWhiteSpace(jwtSecret))
        {
            return jwtSecret.Trim();
        }

        return "DevOnly_Fallback_Jwt_Secret_Key_32Chars_Min!";
    }

    private async Task<string> GenerateUniqueCardCodeAsync()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = GenerateRandomCode(CardCodeLength);
            var exists = await cardRepo.AnyAsync(x => x.Code == candidate);
            if (!exists)
            {
                return candidate;
            }
        }

        throw BusinessException.Internal("生成贺卡分享码失败，请稍后重试");
    }

    private static string GenerateRandomCode(int length)
    {
        Span<char> buffer = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            buffer[i] = CardCodeAlphabet[RandomNumberGenerator.GetInt32(CardCodeAlphabet.Length)];
        }

        return new string(buffer);
    }

    private static string NormalizeAndValidateEmail(string? rawEmail, string errorMessage)
    {
        var email = (rawEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email) || email.Length > 128 || !IsValidEmail(email))
        {
            throw BusinessException.Param(errorMessage);
        }

        return email;
    }

    private static bool IsValidEmail(string email)
    {
        if (email.Contains(' ') || !email.Contains('@') || !email.Contains('.'))
        {
            return false;
        }

        try
        {
            var addr = new MailAddress(email);
            return string.Equals(addr.Address, email, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool FixedTimeEqualsString(string a, string b)
    {
        var bytesA = Encoding.UTF8.GetBytes(a);
        var bytesB = Encoding.UTF8.GetBytes(b);
        return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        var padding = (4 - s.Length % 4) % 4;
        if (padding > 0)
        {
            s = s.PadRight(s.Length + padding, '=');
        }

        return Convert.FromBase64String(s);
    }

    private static string BuildCodeKey(string email) => $"xmas:code:{email}";

    private static string BuildCooldownKey(string email) => $"xmas:cooldown:{email}";

    private sealed record VerifyCodeEntry(string Code, int Attempts, DateTimeOffset ExpiresAt);

    private sealed class XmasTokenPayload
    {
        [JsonPropertyName("uid")]
        public long Uid { get; set; }

        [JsonPropertyName("email")]
        public string Email { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("exp")]
        public long Exp { get; set; }
    }
}
