using Microsoft.AspNetCore.Http;
using web_core_V2.Application.Files.Dto;

namespace web_core_V2.Application.Files;

/// <summary>文件上传接口</summary>
public interface IFileAppService
{
    Task<FileDto> UploadFileAsync(IFormFile file);

    Task<FileDto> GetFileAsync(long id);
}
