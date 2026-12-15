using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Statistics.Dto;
using web_core_V2.Application.Students.Dto;
using web_core_V2.Application.Study.Dto;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Application.Students;

/// <summary>学生管理与学生/家长首页聚合接口（doc 23 / doc 42）</summary>
public interface IStudentAppService
{
    Task<PagedResult<StudentListDto>> GetPagedAsync([FromQuery] StudentQueryInput query);

    Task<List<StudentSimpleDto>> GetSimpleListAsync([FromQuery] string? keyword);

    Task<StudentDetailDto> GetAsync(long id);

    Task<long> CreateAsync([FromBody] CreateStudentInput input);

    Task<long> UpdateStudentAsync(long id, [FromBody] UpdateStudentInput input);

    Task<bool> DeleteStudentAsync(long id);

    Task<bool> BindWechatCodeAsync(long id, [FromBody] BindWechatInput input);

    Task<List<StudentCourseDto>> GetCoursesAsync(long id);

    Task<PagedResult<StudentHistoryDto>> GetAttendanceAsync(long id, [FromQuery] PagedRequest query);

    Task<PagedResult<StudentHistoryDto>> GetHomeworkAsync(long id, [FromQuery] PagedRequest query);

    Task<PagedResult<StudyHistoryDto>> GetStudyRecordsAsync(long id, [FromQuery] PagedRequest query);

    Task<StudentDashboardDto> GetStudentDashboardAsync();

    Task<ParentDashboardDto> GetParentDashboardAsync([FromQuery] long? studentId);

    Task<PagedResult<HomeHomeworkDto>> GetParentHomeworksAsync(
        [FromQuery] long? studentId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20);

    Task<Student> GetOwnedAsync(long id);
}
