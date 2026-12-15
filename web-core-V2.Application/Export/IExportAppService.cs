using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Export.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Export;

/// <summary>异步导出接口（doc 18）</summary>
public interface IExportAppService
{
    Task<long> RequestAttendanceAsync([FromBody] ExportRequestInput input);

    Task<long> RequestHomeworkAsync([FromBody] ExportRequestInput input);

    Task<PagedResult<ExportTaskDto>> GetTasksAsync([FromQuery] PagedRequest query);

    Task<ExportTaskDto> GetTaskAsync(long id);

    /// <summary>由 Hangfire 后台任务调用：生成 CSV 并上传存储</summary>
    Task ProcessAsync(long taskId);
}
