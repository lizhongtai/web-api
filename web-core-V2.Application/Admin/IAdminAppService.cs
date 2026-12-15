using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Admin.Dto;
using web_core_V2.Application.Schedules.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Admin;

/// <summary>管理后台 Dashboard 接口（doc 16）</summary>
public interface IAdminAppService
{
    Task<AdminDashboardDto> GetDashboardAsync();

    Task<List<ScheduleListDto>> GetTodaySchedulesAsync();

    Task<List<TrendPointDto>> GetAttendanceTrendAsync([FromQuery] int days = 7);

    Task<PagedResult<HomeworkAdminDto>> GetHomeworkAsync([FromQuery] PagedRequest query);
}
