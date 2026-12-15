using System.Security.Cryptography;
using SqlSugar;
using web_core_V2.Application.Attendances.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Attendances;

/// <summary>二维码签到服务（doc 7.5 / doc 7.6）</summary>
public sealed class QrCodeService : IScoped
{
    private readonly IAttendanceAppService _attendanceService;

    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<AttendanceQrCode> _attendanceQrCodeRepo;
    private readonly IRepository<Course> _courseRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<Teacher> _teacherRepo;

    private readonly IDataScopeService _dataScope;

    public QrCodeService(
        IDataScopeService dataScope,
        IAttendanceAppService attendanceService,
        IRepository<Attendance> attendanceRepo,
        IRepository<AttendanceQrCode> attendanceQrCodeRepo,
        IRepository<Course> courseRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Student> studentRepo,
        IRepository<Teacher> teacherRepo)
    {
        _dataScope = dataScope;
        _attendanceRepo = attendanceRepo;
        _attendanceQrCodeRepo = attendanceQrCodeRepo;
        _courseRepo = courseRepo;
        _scheduleRepo = scheduleRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _studentRepo = studentRepo;
        _teacherRepo = teacherRepo;

        _attendanceService = attendanceService;
    }

    /// <summary>老师生成二维码（doc 7.1 / doc 7.5）</summary>
    private bool IsTeacherOrAdmin() => CurrentUser.IsAdminOrTeacher;

    public async Task<QrCodeDto> CreateAsync(CreateQrCodeInput input)
    {
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师或管理员可生成签到二维码");
        }

        var schedule = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == input.ScheduleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("课程不存在");

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsSuperAdmin &&
            !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) && schedule.TeacherId != CurrentUser.GetTeacherId())
        {
            throw BusinessException.Forbidden("只能为自己名下的课程生成二维码");
        }

        var now = DateTime.UtcNow;
        var expireSeconds = input.ExpireSeconds is < 30 or > 300 ? 60 : input.ExpireSeconds;

        // 同一节课只保留一个有效二维码
        await _attendanceQrCodeRepo.Updateable()
            .SetColumns(x => x.Status == (int)QrCodeStatus.Expired)
            .Where(x => x.ScheduleId == input.ScheduleId && x.TenantId == CurrentUser.TenantId &&
                        x.Status == (int)QrCodeStatus.Active)
            .ExecuteCommandAsync();

        var entity = new AttendanceQrCode
        {
            ScheduleId = input.ScheduleId,
            Token = GenerateToken(),
            ExpireTime = now.AddSeconds(expireSeconds),
            MaxUseCount = input.MaxUseCount,
            UsedCount = 0,
            Status = (int)QrCodeStatus.Active
        };
        CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

        entity.Id = await _attendanceQrCodeRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();

        return ToDto(entity);
    }

    /// <summary>扫码解析：返回课程信息，不直接签到（doc 7.6）</summary>
    public async Task<QrCodeResolveDto> ResolveAsync(string token)
    {
        EnsureNotParent();

        var qrCode = await GetValidAsync(token);

        var schedule = await _scheduleRepo.AsQueryable()
            .Where(x => x.Id == qrCode.ScheduleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("课程不存在");

        var studentId = await _dataScope.RequireStudentIdAsync();

        var dto = new QrCodeResolveDto
        {
            QrCodeId = qrCode.Id,
            ScheduleId = schedule.Id,
            StartTime = schedule.StartTime,
            EndTime = schedule.EndTime,
            Location = schedule.Location,
            StudentId = studentId,
            StudentName = await _studentRepo.AsQueryable()
                .Where(x => x.Id == studentId)
                .Select(x => x.RealName)
                .FirstAsync() ?? string.Empty,
            UsedCount = qrCode.UsedCount
        };

        dto.CourseName = await _courseRepo.AsQueryable()
            .Where(x => x.Id == schedule.CourseId)
            .Select(x => x.CourseName)
            .FirstAsync() ?? string.Empty;

        dto.TeacherName = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == schedule.TeacherId)
            .Select(x => x.RealName)
            .FirstAsync() ?? string.Empty;

        // 规则 4：当前学生必须属于该 Schedule
        var belongs = await _scheduleStudentRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == schedule.Id && x.StudentId == studentId &&
                           x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        if (!belongs)
        {
            dto.CanSign = false;
            dto.Message = "你不在本节课的学生名单中";
            return dto;
        }

        // 规则 6：重复签到
        var signed = await _attendanceRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == schedule.Id && x.StudentId == studentId &&
                           x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        if (signed)
        {
            dto.CanSign = false;
            dto.Message = "你已完成签到，请勿重复扫码";
            return dto;
        }

        // 「开始上课」闸门：老师未开始上课时学生不能签（doc 30.4）
        if (schedule.Status != (int)ScheduleStatus.InProgress)
        {
            dto.CanSign = false;
            dto.Message = schedule.Status == (int)ScheduleStatus.Scheduled
                ? "老师尚未开始上课，开始后才能签到"
                : "本节课已结束，无法签到";
            return dto;
        }

        dto.CanSign = true;
        dto.Message = "确认签到";
        return dto;
    }

    /// <summary>扫码签到：复用签到服务的幂等逻辑（doc 7.6）</summary>
    public async Task<AttendanceDto> SignAsync(string token)
    {
        EnsureNotParent();

        var qrCode = await GetValidAsync(token);
        var studentId = await _dataScope.RequireStudentIdAsync();

        var belongs = await _scheduleStudentRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == qrCode.ScheduleId && x.StudentId == studentId &&
                           x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                           x.Status != (int)ScheduleStudentStatus.Removed);
        if (!belongs)
        {
            throw BusinessException.Forbidden("你不在本节课的学生名单中");
        }

        var exists = await _attendanceRepo.AsQueryable()
            .AnyAsync(x => x.ScheduleId == qrCode.ScheduleId && x.StudentId == studentId &&
                           x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        if (exists)
        {
            // 幂等：直接返回已有记录
            return await _attendanceService.SignInAsync(new SignInInput
            {
                ScheduleId = qrCode.ScheduleId,
                StudentId = studentId,
                SignInType = (int)SignInType.QrCode
            });
        }

        var dto = await _attendanceService.SignInAsync(new SignInInput
        {
            ScheduleId = qrCode.ScheduleId,
            StudentId = studentId,
            SignInType = (int)SignInType.QrCode
        });

        await IncreaseUsedCountAsync(qrCode);
        return dto;
    }

    /// <summary>停用二维码（doc 7.5）</summary>
    public async Task<bool> DisableAsync(long id)
    {
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师或管理员可停用签到二维码");
        }

        var entity = await _attendanceQrCodeRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("二维码不存在");

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsSuperAdmin &&
            !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            var owned = await _scheduleRepo.AsQueryable()
                .AnyAsync(x => x.Id == entity.ScheduleId && x.TeacherId == CurrentUser.GetTeacherId() &&
                               x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
            if (!owned)
            {
                throw BusinessException.Forbidden("只能停用自己名下课程的二维码");
            }
        }

        entity.Status = (int)QrCodeStatus.Disabled;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _attendanceQrCodeRepo.Updateable(entity)
            .UpdateColumns(x => new { x.Status, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        return true;
    }

    public async Task<QrCodeDto> GetAsync(long id)
    {
        if (!IsTeacherOrAdmin())
        {
            throw BusinessException.Forbidden("仅老师或管理员可查看二维码详情");
        }

        var entity = await _attendanceQrCodeRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("二维码不存在");

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher) && !CurrentUser.IsSuperAdmin &&
            !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            var owned = await _scheduleRepo.AsQueryable()
                .AnyAsync(x => x.Id == entity.ScheduleId && x.TeacherId == CurrentUser.GetTeacherId() &&
                               x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);
            if (!owned)
            {
                throw BusinessException.Forbidden("无权查看该课程的二维码");
            }
        }

        if (entity.Status == (int)QrCodeStatus.Active && entity.ExpireTime < DateTime.UtcNow)
        {
            entity.Status = (int)QrCodeStatus.Expired;
        }

        return ToDto(entity);
    }

    /// <summary>从二维码文本中提取 token（兼容小程序扫码结果）</summary>
    public static string ParseToken(string? qrText)
    {
        if (string.IsNullOrWhiteSpace(qrText))
        {
            throw BusinessException.Param("二维码内容为空");
        }

        var index = qrText.IndexOf(QrCodeConstants.QrCodeScheme, StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? qrText[(index + QrCodeConstants.QrCodeScheme.Length)..].Trim() : qrText.Trim();
    }

    /// <summary>
    /// 家长账号不得扫码解析 / 扫码签到：家长在小程序里是只读旁观角色，
    /// 签到主体只有学生本人或老师代签（doc 25）。
    /// </summary>
    private void EnsureNotParent()
    {
        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            throw BusinessException.Forbidden("家长账号不能扫码签到，请由学生本人扫码");
        }
    }

    /// <summary>规则 1/2/3：Token 未过期 + 状态有效 + Schedule 归属当前租户</summary>
    private async Task<AttendanceQrCode> GetValidAsync(string token)
    {
        var parsed = ParseToken(token);

        var qrCode = await _attendanceQrCodeRepo.AsQueryable()
            .Where(x => x.Token == parsed && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("二维码不存在或已失效");

        if (qrCode.Status == (int)QrCodeStatus.Expired || qrCode.ExpireTime < DateTime.UtcNow)
        {
            throw BusinessException.StatusInvalid("二维码已过期，请老师刷新二维码");
        }

        if (qrCode.Status != (int)QrCodeStatus.Active)
        {
            throw BusinessException.StatusInvalid("二维码已停用");
        }

        if (qrCode.UsedCount >= qrCode.MaxUseCount)
        {
            throw BusinessException.StatusInvalid("二维码使用次数已达上限");
        }

        return qrCode;
    }

    private async Task IncreaseUsedCountAsync(AttendanceQrCode qrCode)
    {
        var now = DateTime.UtcNow;
        var exhausted = (int)QrCodeStatus.Exhausted;
        var active = (int)QrCodeStatus.Active;

        // 原子条件自增，避免高并发扫码丢计数或突破 MaxUseCount
        var affected = await _attendanceQrCodeRepo.Updateable()
            .SetColumns(x => x.UsedCount == x.UsedCount + 1)
            .SetColumns(x => x.UpdatedTime == now)
            .Where(x => x.Id == qrCode.Id &&
                        x.Status == active &&
                        x.UsedCount < x.MaxUseCount &&
                        x.IsDeleted == false)
            .ExecuteCommandAsync();

        if (affected == 0)
        {
            throw BusinessException.StatusInvalid("二维码已停用或使用次数已达上限");
        }

        await _attendanceQrCodeRepo.Updateable()
            .SetColumns(x => x.Status == exhausted)
            .Where(x => x.Id == qrCode.Id &&
                        x.Status == active &&
                        x.UsedCount >= x.MaxUseCount &&
                        x.IsDeleted == false)
            .ExecuteCommandAsync();
    }

    private static string GenerateToken()
    {
        // 高熵随机令牌：不使用 scheduleId / 时间戳派生（doc 7.2）
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static QrCodeDto ToDto(AttendanceQrCode entity) => new()
    {
        Id = entity.Id,
        ScheduleId = entity.ScheduleId,
        Token = entity.Token,
        ExpireTime = entity.ExpireTime,
        MaxUseCount = entity.MaxUseCount,
        UsedCount = entity.UsedCount,
        Status = entity.Status
    };
}
