using System.Security.Cryptography;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Core.Infrastructure.Storage;

public interface IStorageService
{
    Task<FileResource> SaveAsync(
        Stream stream,
        string fileName,
        string? contentType,
        long tenantId,
        long userId,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string fileKey);

    /// <summary>生成可直接展示的下载地址（MinIO/COS=带签名临时 URL；LOCAL=静态路径）</summary>
    Task<string> PresignGetAsync(string fileKey, int expiryMinutes = 120);
}

/// <summary>
/// 本地存储实现：流式计算 SHA-256（修复只写流回读异常）、强制路径边界校验与扩展名白名单
/// </summary>
public sealed class LocalStorageService : IStorageService
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp",
        ".mp4", ".mov", ".m4v", ".webm",
        ".mp3", ".wav", ".m4a", ".aac", ".ogg",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv"
    };

    private readonly string _rootPath;
    private readonly string _rootFullPathWithSep;
    private readonly string _publicPrefix;

    public LocalStorageService(IWebHostEnvironment environment, IConfiguration configuration)
    {
        _publicPrefix = (configuration.GetValue<string>("Storage:PublicPrefix") ?? "/uploads").TrimEnd('/');
        _rootPath = Path.Combine(environment.WebRootPath ?? environment.ContentRootPath, "uploads");
        Directory.CreateDirectory(_rootPath);
        _rootFullPathWithSep = Path.GetFullPath(_rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;
    }

    public async Task<FileResource> SaveAsync(
        Stream stream,
        string fileName,
        string? contentType,
        long tenantId,
        long userId,
        CancellationToken cancellationToken = default)
    {
        var safeName = Path.GetFileName(fileName);
        var extension = Path.GetExtension(safeName).ToLowerInvariant();
        if (string.IsNullOrEmpty(extension) || !AllowedExtensions.Contains(extension))
        {
            throw BusinessException.Param($"不支持的文件扩展名：{extension}");
        }

        var now = DateTime.UtcNow;
        var relativeDir = Path.Combine(tenantId.ToString(), now.ToString("yyyyMMdd"));
        var directory = Path.Combine(_rootPath, relativeDir);
        Directory.CreateDirectory(directory);

        var key = $"{tenantId}/{now:yyyyMMdd}/{Guid.NewGuid():N}{extension}";
        var fullPath = ResolveSafePath(key);

        long totalBytes = 0;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var fileStream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                hasher.AppendData(buffer, 0, read);
                totalBytes += read;
            }
        }

        var hash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

        return new FileResource
        {
            TenantId = tenantId,
            OwnerUserId = userId,
            FileName = safeName,
            FileKey = key,
            FileUrl = $"{_publicPrefix}/{key}",
            MimeType = contentType,
            Size = totalBytes,
            StorageProvider = "LOCAL",
            Hash = hash,
            CreatedTime = DateTime.UtcNow,
            CreatedUserId = userId
        };
    }

    public Task<bool> DeleteAsync(string fileKey)
    {
        if (string.IsNullOrWhiteSpace(fileKey))
        {
            return Task.FromResult(false);
        }

        var fullPath = ResolveSafePath(fileKey);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult(false);
        }

        File.Delete(fullPath);
        return Task.FromResult(true);
    }

    public Task<string> PresignGetAsync(string fileKey, int expiryMinutes = 120)
    {
        var normalized = fileKey.TrimStart('/');
        return Task.FromResult($"{_publicPrefix}/{normalized}");
    }

    private string ResolveSafePath(string fileKey)
    {
        var combined = Path.Combine(_rootPath, fileKey.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar));
        var fullPath = Path.GetFullPath(combined);
        if (!fullPath.StartsWith(_rootFullPathWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw BusinessException.Forbidden("非法的文件存储路径");
        }

        return fullPath;
    }
}
