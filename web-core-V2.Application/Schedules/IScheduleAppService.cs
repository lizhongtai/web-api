using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Schedules.Dto;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Application.Schedules;

/// <summary>排课与周期规则接口（doc 23 / doc 24 / doc 11）</summary>
public interface IScheduleAppService
{
    Task<PagedResult<ScheduleListDto>> GetPagedAsync([FromQuery] ScheduleQueryInput query);

    Task<List<CalendarItemDto>> GetCalendarAsync(
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromQuery] long? teacherId = null,
        [FromQuery] long? courseId = null,
        [FromQuery] string? teacherIds = null);

    Task<List<ScheduleListDto>> GetTodayAsync();

    Task<ScheduleDetailDto> GetDetailAsync(long id);

    Task<CreateScheduleResultDto> CreateAsync([FromBody] CreateScheduleInput input);

    Task<long> UpdateScheduleAsync(long id, [FromBody] UpdateScheduleInput input);

    Task<bool> CancelScheduleAsync(long id, [FromBody] CancelInput input);

    Task<CreateScheduleResultDto> RescheduleAsync(long id, [FromBody] RescheduleInput input);

    Task<LeaveApplyResultDto> ApplyLeaveAsync(long id, [FromBody] LeaveInput input);

    Task<CreateScheduleResultDto> MakeupAsync(long id, [FromBody] MakeupInput input);

    Task<bool> StartScheduleAsync(long id);

    Task<bool> CompleteScheduleAsync(long id, [FromBody] ScheduleCompleteInput? input);

    Task<PagedResult<RescheduleRecordDto>> GetRescheduleRecordsAsync([FromQuery] PagedRequest query);

    Task<PagedResult<LeaveRequestDto>> GetLeaveRequestsAsync([FromQuery] PagedRequest query, [FromQuery] int? status = null);

    Task<bool> ApproveLeaveRequestAsync(long requestId, [FromBody] LeaveApproveInput input);

    Task<int> GenerateFromRulesAsync([FromQuery] int days = 60);

    Task<List<ScheduleRuleDto>> GetRulesAsync();

    Task<long> SaveRuleAsync([FromBody] ScheduleRuleInput input);

    Task<bool> DeleteRuleAsync(long id);

    /// <summary>内部调用：父母确认通过后执行请假落地</summary>
    Task<long> InternalCreateLeaveAsync(Schedule schedule, long studentId, string reason, long applicantId);

    /// <summary>内部调用：取消排课</summary>
    Task CancelAsync(long id, string reason);

    /// <summary>内部调用：获取归属课次</summary>
    Task<Schedule> GetOwnedAsync(long id, bool editable = false);
}
