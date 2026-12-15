using System.Security.Cryptography;
using System.Text;
using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Core.Common.Security;

/// <summary>
/// 密码哈希工具：
/// - 新密码统一采用 PBKDF2-HMAC-SHA512 + 16 字节随机盐（格式：$v2$100000$&lt;salt&gt;$&lt;hash&gt;）；
/// - <see cref="Verify"/> 向下兼容历史静态盐 SHA-256 哈希，配合 <see cref="NeedsRehash"/> 在用户下次登录时无感升级。
/// </summary>
public static class PasswordHasher
{
    private const string V2Prefix = "$v2$";
    private const int DefaultIterations = 100_000;
    private const int SaltSize = 16;
    private const int KeySize = 32;

    public static string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var derived = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            DefaultIterations,
            HashAlgorithmName.SHA512,
            KeySize);

        return $"{V2Prefix}{DefaultIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(derived)}";
    }

    public static bool Verify(string password, string? storedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        if (storedHash.StartsWith(V2Prefix, StringComparison.Ordinal))
        {
            var parts = storedHash.Split('$', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations) || iterations < 10_000)
            {
                return false;
            }

            try
            {
                var salt = Convert.FromBase64String(parts[2]);
                var expected = Convert.FromBase64String(parts[3]);
                var actual = Rfc2898DeriveBytes.Pbkdf2(
                    password,
                    salt,
                    iterations,
                    HashAlgorithmName.SHA512,
                    expected.Length);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        // 兼容历史 SHA-256 哈希
        var legacy = HashLegacy(password);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(legacy),
            Encoding.UTF8.GetBytes(storedHash.Trim().ToLowerInvariant()));
    }

    public static bool NeedsRehash(string? storedHash)
        => string.IsNullOrWhiteSpace(storedHash) || !storedHash.StartsWith(V2Prefix, StringComparison.Ordinal);

    private static string HashLegacy(string password)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{password}|{AppConstants.DefaultPassword}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
