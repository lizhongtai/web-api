using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Reports.Dto;

namespace web_core_V2.Application.Reports;

/// <summary>学习报告接口（doc 16）</summary>
public interface IReportAppService
{
    Task<StudentReportDto> GetStudentReportAsync(long studentId, [FromQuery] ReportPeriodInput input);

    Task<List<AttendanceRecordDto>> GetStudentAttendanceAsync(long studentId, [FromQuery] ReportPeriodInput input);

    Task<List<HomeworkRecordDto>> GetStudentHomeworkAsync(long studentId, [FromQuery] ReportPeriodInput input);

    Task<List<KnowledgeMasteryDto>> GetStudentKnowledgeAsync(long studentId);

    Task<List<ReportTrendPointDto>> GetStudentTrendAsync(long studentId, [FromQuery] DateTime from, [FromQuery] DateTime to);

    Task<GeneratedReportDto> GenerateStudentReportAsync(long studentId, [FromQuery] int periodType = 2);

    Task<ParentReportDto> GetParentReportAsync(long studentId, [FromQuery] ReportPeriodInput input);

    Task<TeacherReportDto> GetTeacherReportAsync(long teacherId, [FromQuery] ReportPeriodInput input);

    Task<List<TeacherStudentReportDto>> GetTeacherStudentsAsync(long teacherId, [FromQuery] ReportPeriodInput input);

    Task<TeacherReportDto> GetTeacherAttendanceAsync(long teacherId, [FromQuery] ReportPeriodInput input);

    Task<TeacherReportDto> GetTeacherHomeworkAsync(long teacherId, [FromQuery] ReportPeriodInput input);

    Task<TenantReportDto> GetTenantReportAsync([FromQuery] ReportPeriodInput input);

    Task<TenantReportDto> GetTenantCourseAsync([FromQuery] ReportPeriodInput input);

    Task<TenantReportDto> GetTenantAttendanceAsync([FromQuery] ReportPeriodInput input);

    Task<TenantReportDto> GetTenantHomeworkAsync([FromQuery] ReportPeriodInput input);
}
