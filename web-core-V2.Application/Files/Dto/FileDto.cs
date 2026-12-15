namespace web_core_V2.Application.Files.Dto;

public sealed class FileDto
{
    public long Id { get; set; }

    public string FileName { get; set; } = string.Empty;

    public string FileUrl { get; set; } = string.Empty;

    /// <summary>可直接展示的地址（MinIO/COS=带签名临时 URL，有效期 2 小时；LOCAL=静态路径）</summary>
    public string ViewUrl { get; set; } = string.Empty;

    public string? MimeType { get; set; }

    public long Size { get; set; }
}
