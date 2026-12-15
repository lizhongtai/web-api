using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Attendances.Dto;

namespace web_core_V2.Application.Attendances;

/// <summary>考勤与二维码签到接口（doc 23 / doc 25）</summary>
public interface IAttendanceAppService
{
    Task<List<AttendanceDto>> GetByScheduleAsync(long scheduleId);

    Task<AttendanceDto> SignInAsync([FromBody] SignInInput input);

    Task<AttendanceDto> SignOutAsync([FromBody] SignOutInput input);

    Task<AttendanceDto> UpdateAsync(long id, [FromBody] UpdateAttendanceInput input);

    Task<List<AttendanceStatisticsDto>> GetStatisticsAsync(
        [FromQuery] long? studentId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to);

    Task<QrCodeDto> CreateQrCodeAsync([FromBody] CreateQrCodeInput input);

    Task<QrCodeResolveDto> ResolveQrCodeAsync([FromBody] QrCodeTokenInput input);

    Task<AttendanceDto> SignByQrCodeAsync([FromBody] QrCodeTokenInput input);

    Task<bool> DisableQrCodeAsync([FromBody] QrCodeDisableInput input);

    Task<QrCodeDto> GetQrCodeAsync(long id);
}
