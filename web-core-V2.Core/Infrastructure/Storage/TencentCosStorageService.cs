using Microsoft.Extensions.Options;
using Minio;
using Minio.DataModel.Args;
using Minio.Exceptions;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Options;

namespace web_core_V2.Core.Infrastructure.Storage;

/// <summary>
/// 腾讯云 COS 对象存储实现（Singleton 安全，支持非可寻址流上传）。
/// </summary>
public sealed class TencentCosStorageService : IStorageService
{
    private readonly IMinioClient _client;
    private readonly string _bucket;
    private readonly string _publicBase;

    public TencentCosStorageService(IOptions<StorageOptions> options)
    {
        var cos = options.Value.TencentCos;
        if (string.IsNullOrWhiteSpace(cos.SecretId) || string.IsNullOrWhiteSpace(cos.SecretKey))
        {
            throw new InvalidOperationException("缺少 Storage:TencentCos:SecretId 或 SecretKey");
        }

        if (string.IsNullOrWhiteSpace(cos.Bucket))
        {
            throw new InvalidOperationException("缺少 Storage:TencentCos:Bucket（格式如 teacherhub-1250000000）");
        }

        var region = string.IsNullOrWhiteSpace(cos.Region) ? "ap-shanghai" : cos.Region.Trim();
        _bucket = cos.Bucket.Trim();
        var endpoint = $"cos.{region}.myqcloud.com";

        var builder = new MinioClient()
            .WithEndpoint(endpoint)
            .WithRegion(region)
            .WithCredentials(cos.SecretId.Trim(), cos.SecretKey.Trim());

        if (cos.UseHttps)
        {
            builder = builder.WithSSL();
        }

        _client = builder.Build();

        var scheme = cos.UseHttps ? "https" : "http";
        _publicBase = !string.IsNullOrWhiteSpace(cos.PublicDomain)
            ? cos.PublicDomain.TrimEnd('/')
            : $"{scheme}://{_bucket}.{endpoint}";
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
        var now = DateTime.UtcNow;
        var key = $"{tenantId}/{now:yyyyMMdd}/{Guid.NewGuid():N}{extension}";

        var objectSize = stream.CanSeek ? stream.Length - stream.Position : -1L;
        await _client.PutObjectAsync(new PutObjectArgs()
            .WithBucket(_bucket)
            .WithObject(key)
            .WithStreamData(stream)
            .WithObjectSize(objectSize)
            .WithContentType(contentType ?? "application/octet-stream"), cancellationToken);

        var recordedSize = stream.CanSeek ? stream.Length : Math.Max(0, objectSize);
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        return new FileResource
        {
            TenantId = tenantId,
            OwnerUserId = userId,
            FileName = safeName,
            FileKey = key,
            FileUrl = $"{_publicBase}/{key}",
            MimeType = contentType,
            Size = recordedSize,
            StorageProvider = "COS",
            Hash = string.Empty,
            CreatedTime = DateTime.UtcNow,
            CreatedUserId = userId
        };
    }

    public async Task<bool> DeleteAsync(string fileKey)
    {
        try
        {
            await _client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(_bucket).WithObject(fileKey));
            return true;
        }
        catch (ObjectNotFoundException)
        {
            return false;
        }
    }

    public async Task<string> PresignGetAsync(string fileKey, int expiryMinutes = 120)
    {
        return await _client.PresignedGetObjectAsync(new PresignedGetObjectArgs()
            .WithBucket(_bucket)
            .WithObject(fileKey)
            .WithExpiry(expiryMinutes * 60));
    }
}
