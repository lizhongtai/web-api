using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Furion.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Options;

namespace web_core_V2.Core.Infrastructure.Auth;

public sealed class LoginToken
{
    public string AccessToken { get; set; } = string.Empty;

    public string RefreshToken { get; set; } = string.Empty;

    public DateTime AccessTokenExpires { get; set; }

    public DateTime RefreshTokenExpires { get; set; }

    public long UserId { get; set; }

    public long TenantId { get; set; }

    public int UserType { get; set; }
}

public interface IJwtTokenService
{
    LoginToken CreateToken(SysUser user, IEnumerable<string> roles, long? teacherId = null, long? studentId = null);

    ClaimsPrincipal? GetPrincipalFromExpiredToken(string token);
}

/// <summary>
/// JWT 签发与过期令牌解析（强制校验 HS256 签名算法，附加 jti / iat）
/// </summary>
public sealed class JwtTokenService(IOptions<JwtOptions> options) : IJwtTokenService, IScoped
{
    private readonly JwtOptions _options = options.Value;

    public LoginToken CreateToken(SysUser user, IEnumerable<string> roles, long? teacherId = null, long? studentId = null)
    {
        var now = DateTime.UtcNow;
        var accessExpires = now.AddMinutes(_options.AccessTokenMinutes);
        var refreshExpires = now.AddDays(_options.RefreshTokenDays);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64),
            new(AppConstants.ClaimTypes.UserId, user.Id.ToString()),
            new(AppConstants.ClaimTypes.TenantId, user.TenantId.ToString()),
            new(AppConstants.ClaimTypes.UserType, user.UserType.ToString()),
            new(AppConstants.ClaimTypes.Nickname, user.Nickname)
        };

        if (teacherId.HasValue)
        {
            claims.Add(new Claim("teacher_id", teacherId.Value.ToString()));
        }

        if (studentId.HasValue)
        {
            claims.Add(new Claim("student_id", studentId.Value.ToString()));
        }

        foreach (var role in roles.Distinct())
        {
            claims.Add(new Claim(AppConstants.ClaimTypes.Role, role));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SecretKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var jwt = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: claims,
            notBefore: now,
            expires: accessExpires,
            signingCredentials: credentials);

        return new LoginToken
        {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(jwt),
            RefreshToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)),
            AccessTokenExpires = accessExpires,
            RefreshTokenExpires = refreshExpires,
            UserId = user.Id,
            TenantId = user.TenantId,
            UserType = user.UserType
        };
    }

    public ClaimsPrincipal? GetPrincipalFromExpiredToken(string token)
    {
        var handler = new JwtSecurityTokenHandler();
        try
        {
            var principal = handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = _options.Issuer,
                ValidateAudience = true,
                ValidAudience = _options.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SecretKey)),
                ValidateLifetime = false
            }, out var securityToken);

            if (securityToken is not JwtSecurityToken jwtToken ||
                !string.Equals(jwtToken.Header.Alg, SecurityAlgorithms.HmacSha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return principal;
        }
        catch
        {
            return null;
        }
    }
}
