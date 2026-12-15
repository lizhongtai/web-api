using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Files.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Storage;

namespace web_core_V2.Application.Files;

/// <summary>文件上传服务（作业附件 / 头像，单端点放行 100MB 上限）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class FileAppService : IFileAppService, IDynamicApiController, IScoped
{
    private const long MaxFileSizeBytes = 104_857_600L; // 100MB

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp",
        ".mp4", ".mov", ".m4v", ".webm",
        ".mp3", ".wav", ".m4a", ".aac", ".ogg",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv"
    };

    private static readonly string[] AllowedMimePrefixes =
    [
        "image/", "video/", "audio/",
        "application/pdf", "application/msword",
        "application/vnd.openxmlformats-officedocument.",
        "application/vnd.ms-",
        "text/plain", "text/csv",
        "application/octet-stream"
    ];

    private readonly IStorageService _storage;

    private readonly IRepository<FileResource> _fileResourceRepo;

    public FileAppService(
        IStorageService storage,
        IRepository<FileResource> fileResourceRepo)
    {
        _fileResourceRepo = fileResourceRepo;

        _storage = storage;
    }

    /// <summary>上传文件（校验大小、扩展名与 MIME 白名单）</summary>
    [Route("/api/files/upload")]
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(104_857_600L)]
    [RequestFormLimits(MultipartBodyLengthLimit = 104_857_600L)]
    public async Task<FileDto> UploadFileAsync(IFormFile file)
    {
        if (file is null || file.Length == 0)
        {
            throw new BusinessException(ErrorCode.ParamError, "请选择要上传的文件");
        }

        await using var stream = file.OpenReadStream();
        return await UploadAsync(stream, file.FileName, file.ContentType, file.Length);
    }

    [Route("/api/files/{id:long}")]
    [HttpGet]
    public async Task<FileDto> GetFileAsync(long id)
    {
        var files = await GetAsync(id);
        return files.Count == 0
            ? throw new BusinessException(ErrorCode.NotFound, "文件不存在")
            : files[0];
    }

    [NonAction]
    public async Task<FileDto> UploadAsync(Stream stream, string fileName, string? contentType, long? declaredLength = null)
    {
        if (stream is { CanRead: false })
        {
            throw new BusinessException(ErrorCode.FileUploadFailed, "文件不可读取");
        }

        var safeName = Path.GetFileName(fileName ?? string.Empty);
        var ext = Path.GetExtension(safeName).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext) || !AllowedExtensions.Contains(ext))
        {
            throw BusinessException.Param($"不支持上传 {ext} 类型文件");
        }

        if (!string.IsNullOrWhiteSpace(contentType) &&
            !AllowedMimePrefixes.Any(p => contentType.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            throw BusinessException.Param($"不支持的文件 MIME 类型：{contentType}");
        }

        var length = declaredLength ?? (stream.CanSeek ? stream.Length : 0);
        if (length > MaxFileSizeBytes)
        {
            throw BusinessException.Param("单个文件大小不能超过 100MB");
        }

        try
        {
            var resource = await _storage.SaveAsync(stream, safeName, contentType, CurrentUser.TenantId, CurrentUser.UserId);
            resource.Id = await _fileResourceRepo.Insertable(resource).ExecuteReturnBigIdentityAsync();

            return new FileDto
            {
                Id = resource.Id,
                FileName = resource.FileName,
                FileUrl = resource.FileUrl,
                ViewUrl = await _storage.PresignGetAsync(resource.FileKey),
                MimeType = resource.MimeType,
                Size = resource.Size
            };
        }
        catch (BusinessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new BusinessException(ErrorCode.FileUploadFailed, $"文件上传失败：{ex.Message}");
        }
    }

    [NonAction]
    public async Task<List<FileDto>> GetAsync(params long[] ids)
    {
        if (ids.Length == 0)
        {
            return [];
        }

        var query = _fileResourceRepo.AsQueryable()
            .Where(x => ids.Contains(x.Id) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        // 非管理员/非老师仅允许读取本人上传的文件（避免越权遍历他人文件 ID）
        if (!CurrentUser.IsAdminOrTeacher)
        {
            query = query.Where(x => x.OwnerUserId == CurrentUser.UserId);
        }

        var entities = await query.ToListAsync();

        var rows = new List<FileDto>(entities.Count);
        foreach (var e in entities)
        {
            rows.Add(new FileDto
            {
                Id = e.Id,
                FileName = e.FileName,
                FileUrl = e.FileUrl,
                ViewUrl = await _storage.PresignGetAsync(e.FileKey),
                MimeType = e.MimeType,
                Size = e.Size
            });
        }

        return rows;
    }
}
