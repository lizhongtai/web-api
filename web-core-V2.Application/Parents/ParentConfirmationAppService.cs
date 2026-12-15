using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Homeworks;
using web_core_V2.Application.Parents.Dto;
using web_core_V2.Application.Schedules;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Parents;

/// <summary>父母确认中心服务（2026-09 需求三）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class ParentConfirmationAppService : IParentConfirmationAppService, IDynamicApiController, IScoped
{
    private readonly IMessageWriter _messageWriter;
    private readonly IHomeworkAppService _homeworkService;
    private readonly IScheduleAppService _scheduleService;

    private readonly IRepository<Homework> _homeworkRepo;
    private readonly IRepository<ParentConfirmation> _parentConfirmationRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo;

    private readonly IDataScopeService _dataScope;

    public ParentConfirmationAppService(
        IDataScopeService dataScope,
        IMessageWriter messageWriter,
        IHomeworkAppService homeworkService,
        IScheduleAppService scheduleService,
        IRepository<Homework> homeworkRepo,
        IRepository<ParentConfirmation> parentConfirmationRepo,
        IRepository<ParentStudent> parentStudentRepo,
        IRepository<Schedule> scheduleRepo)
    {
        _dataScope = dataScope;
        _homeworkRepo = homeworkRepo;
        _parentConfirmationRepo = parentConfirmationRepo;
        _parentStudentRepo = parentStudentRepo;
        _scheduleRepo = scheduleRepo;

        _messageWriter = messageWriter;
        _homeworkService = homeworkService;
        _scheduleService = scheduleService;
    }

    /// <summary>家长端确认列表：只能看到自己绑定孩子的确认单（含已处理的历史记录）</summary>
    [Route("/api/parent-confirmations")]
    [HttpGet]
    public async Task<PagedResult<ParentConfirmListDto>> GetPagedAsync([FromQuery] ParentConfirmQueryInput query)
    {
        if (!IsParent())
        {
            throw BusinessException.Forbidden("仅家长可访问确认中心");
        }

        var childIds = await _dataScope.GetMyChildIdsAsync();
        if (childIds.Count == 0)
        {
            return new PagedResult<ParentConfirmListDto>
            {
                Items = [],
                Page = query.Page,
                PageSize = query.Take,
                Total = 0
            };
        }

        RefAsync<int> total = 0;

        var items = await _parentConfirmationRepo.AsQueryable()
            .InnerJoin<Student>((pc, s) => pc.StudentId == s.Id)
            .Where((pc, s) => childIds.Contains(pc.StudentId) &&
                              pc.TenantId == CurrentUser.TenantId && pc.IsDeleted == false && s.IsDeleted == false)
            .WhereIF(query.Status.HasValue, (pc, s) => pc.Status == query.Status!.Value)
            .OrderByDescending((pc, s) => pc.CreatedTime)
            .Select((pc, s) => new ParentConfirmListDto
            {
                Id = pc.Id,
                StudentId = pc.StudentId,
                StudentName = s.RealName,
                BizType = pc.BizType,
                BizId = pc.BizId,
                Summary = pc.Summary,
                Payload = pc.Payload,
                Status = pc.Status,
                CreatedTime = pc.CreatedTime,
                HandledTime = pc.HandledTime,
                ResultRemark = pc.ResultRemark
            })
            .ToPageListAsync(query.Page, query.Take, total);

        foreach (var item in items)
        {
            item.BizTypeName = EnumDisplay.ParentConfirmBizTypeText(item.BizType);
            item.StatusName = EnumDisplay.ParentConfirmStatusText(item.Status);
        }

        await FillBizContextAsync(items);

        return new PagedResult<ParentConfirmListDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>
    /// 处理确认单（同意 / 拒绝）。
    /// 并发防护：只有一条 UPDATE（Status=Pending → 目标态）能成功，其余直接报「已处理」。
    /// </summary>
    [Route("/api/parent-confirmations/{id:long}/handle")]
    [HttpPost]
    [OperationLog("ParentConfirmation", "Handle")]
    public async Task<bool> HandleConfirmationAsync(long id, [FromBody] ParentConfirmHandleInput input)
    {
        if (!IsParent())
        {
            throw BusinessException.Forbidden("仅家长可处理确认单");
        }

        var confirmation = await _parentConfirmationRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("确认单不存在");

        if (!await _dataScope.IsMyChildAsync(confirmation.StudentId))
        {
            throw BusinessException.Forbidden("只能处理自己孩子的确认单");
        }

        if (confirmation.Status != (int)ParentConfirmStatus.Pending)
        {
            throw BusinessException.StatusInvalid("该确认单已处理");
        }

        var targetStatus = input.Approved ? (int)ParentConfirmStatus.Approved : (int)ParentConfirmStatus.Rejected;

        confirmation.Status = targetStatus;
        confirmation.HandlerUserId = CurrentUser.UserId;
        confirmation.ResultRemark = input.Remark;
        confirmation.HandledTime = DateTime.UtcNow;
        CurrentUser.FillUpdate(confirmation, CurrentUser.UserId);

        var tran = await _parentConfirmationRepo.AsSugarClient().Ado.UseTranAsync(async () =>
        {
            var affected = await _parentConfirmationRepo.Updateable()
                .SetColumns(x => new ParentConfirmation
                {
                    Status = confirmation.Status,
                    HandlerUserId = CurrentUser.UserId,
                    ResultRemark = confirmation.ResultRemark,
                    HandledTime = confirmation.HandledTime,
                    UpdatedTime = confirmation.UpdatedTime,
                    UpdatedUserId = CurrentUser.UserId
                })
                .Where(x => x.Id == id && x.Status == (int)ParentConfirmStatus.Pending && x.IsDeleted == false)
                .ExecuteCommandAsync();

            if (affected == 0)
            {
                throw BusinessException.StatusInvalid("该确认单已处理");
            }

            if (confirmation.BizType == (int)ParentConfirmBizType.HomeworkComplete)
            {
                await HandleHomeworkCompleteAsync(confirmation, input.Approved);
            }
            else if (confirmation.BizType == (int)ParentConfirmBizType.LeaveRequest)
            {
                await HandleLeaveRequestAsync(confirmation, input.Approved);
            }
            else
            {
                throw BusinessException.StatusInvalid("未知的确认业务类型");
            }
        });

        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("处理确认单失败");
        }

        return true;
    }

    /// <summary>作业完成确认：同意 → 真正落「完成」并通知教师；拒绝 → 通知学生</summary>
    private async Task HandleHomeworkCompleteAsync(ParentConfirmation confirmation, bool approved)
    {
        if (approved)
        {
            // InternalCompleteAsync 幂等（已完成直接 return），重复确认不会重复通知
            await _homeworkService.InternalCompleteAsync(
                confirmation.StudentId, confirmation.BizId, confirmation.Payload, byParent: false);
            return;
        }

        await _messageWriter.SendToStudentAsync(
            CurrentUser.TenantId,
            confirmation.StudentId,
            MessageType.Homework,
            "作业完成未获确认",
            $"父母未同意你的作业完成申请：{confirmation.Summary}" +
            (string.IsNullOrWhiteSpace(confirmation.ResultRemark) ? string.Empty : $"，原因：{confirmation.ResultRemark}"),
            RelatedType.Homework,
            confirmation.BizId);
    }

    /// <summary>请假确认：同意 → 落请假单并通知教师审批；拒绝 → 通知学生</summary>
    private async Task HandleLeaveRequestAsync(ParentConfirmation confirmation, bool approved)
    {
        if (approved)
        {
            var schedule = await _scheduleRepo.AsQueryable()
                .Where(x => x.Id == confirmation.BizId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .FirstAsync() ?? throw BusinessException.NotFound("课程不存在或已删除");

            if (schedule.Status == (int)ScheduleStatus.Cancelled)
            {
                throw BusinessException.StatusInvalid("课程已取消，无法确认请假");
            }

            await _scheduleService.InternalCreateLeaveAsync(
                schedule, confirmation.StudentId, confirmation.Payload ?? string.Empty, confirmation.ApplicantId);

            await _messageWriter.SendToStudentAsync(
                CurrentUser.TenantId,
                confirmation.StudentId,
                MessageType.Leave,
                "父母已同意请假",
                "父母已同意你的请假申请，等待老师审批",
                RelatedType.Schedule,
                confirmation.BizId);
            return;
        }

        await _messageWriter.SendToStudentAsync(
            CurrentUser.TenantId,
            confirmation.StudentId,
            MessageType.Leave,
            "请假未获父母确认",
            $"父母未同意你的请假申请：{confirmation.Summary}" +
            (string.IsNullOrWhiteSpace(confirmation.ResultRemark) ? string.Empty : $"，原因：{confirmation.ResultRemark}"),
            RelatedType.Schedule,
            confirmation.BizId);
    }

    /// <summary>补充业务上下文，前端卡片直接展示</summary>
    private async Task FillBizContextAsync(List<ParentConfirmListDto> items)
    {
        var homeworkIds = items.Where(x => x.BizType == (int)ParentConfirmBizType.HomeworkComplete)
            .Select(x => x.BizId).Distinct().ToList();
        var scheduleIds = items.Where(x => x.BizType == (int)ParentConfirmBizType.LeaveRequest)
            .Select(x => x.BizId).Distinct().ToList();

        if (homeworkIds.Count > 0)
        {
            var titles = await _homeworkRepo.AsQueryable()
                .Where(x => homeworkIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Title })
                .ToListAsync();
            foreach (var item in items)
            {
                item.HomeworkTitle = titles.FirstOrDefault(x => x.Id == item.BizId)?.Title;
            }
        }

        if (scheduleIds.Count > 0)
        {
            var schedules = await _scheduleRepo.AsQueryable()
                .Where(x => scheduleIds.Contains(x.Id))
                .Select(x => new { x.Id, x.StartTime })
                .ToListAsync();
            foreach (var item in items)
            {
                item.ScheduleStart = schedules.FirstOrDefault(x => x.Id == item.BizId)?.StartTime;
            }
        }
    }

    private bool IsParent() => CurrentUser.IsInRole(AppConstants.Role.Parent);
}
