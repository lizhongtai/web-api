using web_core_V2.Application.System.Dto;

namespace web_core_V2.Application.System;

/// <summary>定时任务执行报表接口</summary>
public interface IJobReportAppService
{
    Task<JobReportDto> GetReportAsync();

    object TriggerJob(string id);
}
