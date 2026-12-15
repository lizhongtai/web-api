namespace web_core_V2.Core.Common.Results;

/// <summary>
/// 统一返回结构（doc 24/28）：{ code, message, data }
/// </summary>
public sealed class ApiResult
{
    public int Code { get; set; }

    public string Message { get; set; } = "success";

    public object? Data { get; set; }

    public bool Success => Code == 0;

    public static ApiResult<T> Ok<T>(T data, string message = "success")
        => new() { Code = 0, Message = message, Data = data };

    public static ApiResult<T> Fail<T>(int code, string message, T data = default!)
        => new() { Code = code, Message = message, Data = data };
}

public sealed class ApiResult<T>
{
    public int Code { get; set; }

    public string Message { get; set; } = "success";

    public T? Data { get; set; }

    public bool Success => Code == 0;
}

/// <summary>
/// 统一分页返回（doc 28）
/// </summary>
public sealed class PagedResult<T>
{
    public List<T> Items { get; set; } = [];

    public int Page { get; set; }

    public int PageSize { get; set; }

    public long Total { get; set; }

    public int TotalPage => PageSize <= 0 ? 0 : (int)Math.Ceiling(Total / (double)PageSize);

    public static PagedResult<T> Empty(int page, int pageSize) => new() { Page = page, PageSize = pageSize };
}

/// <summary>
/// 统一分页请求
/// </summary>
public class PagedRequest
{
    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = 20;

    public string? Keyword { get; set; }

    public int Skip => (Math.Max(Page, 1) - 1) * Take;

    /// <summary>
    /// 实际取多少条。
    /// ⚠️ 曾经写成「PageSize &gt; 100 就退回 20」——调用方传 1000 悄悄只拿到最早 20 条，
    /// 且没有任何报错，排课日历因此漏掉整月中后段的课。现在改为**钳制到上限**：
    /// 要更多条请翻页（见 GetCalendarAsync）。
    /// </summary>
    public int Take => PageSize < 1 ? 20 : Math.Min(PageSize, 100);
}
