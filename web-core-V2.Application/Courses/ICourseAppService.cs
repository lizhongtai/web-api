using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Courses.Dto;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Application.Courses;

/// <summary>课程接口（doc 23）</summary>
public interface ICourseAppService
{
    Task<PagedResult<CourseListDto>> GetPagedAsync([FromQuery] CourseQueryInput query);

    Task<List<CourseSimpleDto>> GetSimpleListAsync();

    Task<CourseStatisticsDto> GetStatisticsAsync([FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] long? teacherId = null, [FromQuery] string? teacherIds = null);

    Task<CourseDetailDto> GetAsync(long id);

    Task<long> CreateAsync([FromBody] CourseInput input);

    Task<long> UpdateCourseAsync(long id, [FromBody] CourseInput input);

    Task<bool> DeleteCourseAsync(long id);

    Task<bool> AddStudentCourseAsync(long id, [FromBody] CourseStudentInput input);

    Task<bool> RemoveStudentCourseAsync(long id, long studentId);

    Task<Course> GetOwnedAsync(long id);
}
