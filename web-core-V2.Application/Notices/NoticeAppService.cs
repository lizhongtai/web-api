using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Notices.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;
using System.Net;
using System.Text;

namespace web_core_V2.Application.Notices;

/// <summary>通知公告服务</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed partial class NoticeAppService : INoticeAppService, IDynamicApiController, IScoped
{
    private static readonly string[] AdminTargetRoles =
    [
        AppConstants.Role.Student, AppConstants.Role.Parent, AppConstants.Role.Teacher
    ];

    private static readonly string[] TeacherTargetRoles =
    [
        AppConstants.Role.Student, AppConstants.Role.Parent
    ];

    /// <summary>
    /// 角色中文名。发布人身份也要从这里取：缺了管理员两档时
    /// RoleName() 会把原始枚举名（SUPER_ADMIN）直接吐到小程序与后台的「出处」上。
    /// </summary>
    private static readonly Dictionary<string, (string Name, string Description)> RoleMeta = new()
    {
        [AppConstants.Role.Student] = ("学生", "学生端小程序 · 我的课程 / 作业 / 通知"),
        [AppConstants.Role.Parent] = ("家长", "家长端小程序 · 孩子的课表与通知"),
        [AppConstants.Role.Teacher] = ("老师", "老师端（小程序 + 后台）· 仅管理员可投递"),
        [AppConstants.Role.SuperAdmin] = ("超级管理员", "平台管理员 · 可投递全部角色"),
        [AppConstants.Role.TenantAdmin] = ("工作室管理员", "机构管理员 · 可投递全部角色")
    };

    private readonly IMessageWriter _messageWriter;
    private readonly ISqlSugarClient _sqlSugarClient;

    private readonly IRepository<Message> _messageRepo;
    private readonly IRepository<Notice> _noticeRepo;
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IRepository<SysUserRole> _sysUserRoleRepo;
    private readonly IRepository<Teacher> _teacherRepo;

    public NoticeAppService(
        IMessageWriter messageWriter,
        ISqlSugarClient sqlSugarClient,
        IRepository<Message> messageRepo,
        IRepository<Notice> noticeRepo,
        IRepository<SysUser> sysUserRepo,
        IRepository<SysUserRole> sysUserRoleRepo,
        IRepository<Teacher> teacherRepo)
    {
        _sqlSugarClient = sqlSugarClient;
        _messageRepo = messageRepo;
        _noticeRepo = noticeRepo;
        _sysUserRepo = sysUserRepo;
        _sysUserRoleRepo = sysUserRoleRepo;
        _teacherRepo = teacherRepo;

        _messageWriter = messageWriter;
    }

    // ------------------------------------------------------------------
    // 发布人身份与可投递范围
    // ------------------------------------------------------------------

    /// <summary>当前登录人可投递的角色（空数组 = 没有发布权限）</summary>
    private string[] AllowedTargetRoles()
    {
        if (CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            return AdminTargetRoles;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            return TeacherTargetRoles;
        }

        return [];
    }

    private void RequirePublisher()
    {
        if (AllowedTargetRoles().Length == 0)
        {
            throw BusinessException.Forbidden("仅管理员与老师可发布通知");
        }
    }

    /// <summary>发布人角色码（管理员优先，其次老师）</summary>
    private string PublisherRoleCode()
    {
        if (CurrentUser.IsSuperAdmin)
        {
            return AppConstants.Role.SuperAdmin;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            return AppConstants.Role.TenantAdmin;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            return AppConstants.Role.Teacher;
        }

        return string.Empty;
    }

    /// <summary>可见范围选择项（发布弹窗用）</summary>
    [Route("/api/notices/audience-options")]
    [HttpGet]
    public Task<List<NoticeAudienceOptionDto>> GetAudienceOptionsAsync()
    {
        RequirePublisher();

        var allowed = AllowedTargetRoles();

        var options = AdminTargetRoles
            .Select(code =>
            {
                var meta = RoleMeta[code];
                var isAllowed = allowed.Contains(code);
                return new NoticeAudienceOptionDto
                {
                    RoleCode = code,
                    RoleName = meta.Name,
                    Description = meta.Description,
                    Allowed = isAllowed,
                    // 默认勾选全部可投递角色（最常见诉求：投给所有能看到的人）
                    DefaultSelected = isAllowed
                };
            })
            .ToList();

        return Task.FromResult(options);
    }

    // ------------------------------------------------------------------
    // 发布
    // ------------------------------------------------------------------

    [Route("/api/notices")]
    [HttpPost]
    [OperationLog("Notice", "Publish")]
    public async Task<long> PublishAsync([FromBody] PublishNoticeInput input)
    {
        RequirePublisher();

        var title = (input.Title ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(title))
        {
            throw BusinessException.Param("通知标题不能为空");
        }

        if (title.Length > 200)
        {
            throw BusinessException.Param("通知标题不能超过 200 个字符");
        }

        var content = SanitizeHtml(input.Content);
        if (string.IsNullOrWhiteSpace(StripHtml(content)))
        {
            throw BusinessException.Param("通知正文不能为空");
        }

        var allowed = AllowedTargetRoles();
        var targets = NormalizeTargetRoles(input.TargetRoles);

        if (targets.Count == 0)
        {
            throw BusinessException.Param("请至少选择一个可见范围（学生 / 家长）");
        }

        var illegal = targets.Where(x => !allowed.Contains(x)).ToList();
        if (illegal.Count > 0)
        {
            throw BusinessException.Forbidden($"无权向「{string.Join("、", illegal.Select(RoleName))}」发布通知");
        }

        var now = DateTime.UtcNow;
        var publisherName = await ResolvePublisherNameAsync();

        var notice = new Notice
        {
            Title = title,
            Content = content,
            Summary = BuildSummary(content),
            TargetRoles = string.Join(',', targets),
            PublisherId = CurrentUser.UserId,
            PublisherName = publisherName,
            PublisherRole = PublisherRoleCode(),
            IsTop = input.IsTop,
            PublishTime = now,
            Status = (int)NoticeStatus.Published
        };
        CurrentUser.FillCreate(notice, CurrentUser.TenantId, CurrentUser.UserId);

        var db = _sqlSugarClient;
        db.AsTenant().BeginTran();
        try
        {
            notice.Id = await _noticeRepo.Insertable(notice).ExecuteReturnBigIdentityAsync();

            var receivers = await ResolveReceiverUserIdsAsync(targets);
            if (receivers.Count > 0)
            {
                await _messageWriter.SendToManyAsync(
                    CurrentUser.TenantId,
                    receivers,
                    MessageType.Notice,
                    title,
                    notice.Summary,
                    RelatedType.Notice,
                    notice.Id);
            }

            notice.ReceiverCount = receivers.Count;
            await _noticeRepo.Updateable(notice)
                .UpdateColumns(x => new { x.ReceiverCount })
                .ExecuteCommandAsync();

            db.AsTenant().CommitTran();
        }
        catch
        {
            db.AsTenant().RollbackTran();
            throw;
        }

        return notice.Id;
    }

    // ------------------------------------------------------------------
    // 列表 / 详情
    // ------------------------------------------------------------------

    /// <summary>管理端列表：管理员看全租户，老师只看自己发布的</summary>
    [Route("/api/notices/manage")]
    [HttpGet]
    public async Task<PagedResult<NoticeDto>> GetManagePagedAsync([FromQuery] NoticeQueryInput query)
    {
        RequirePublisher();

        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);

        RefAsync<int> total = 0;
        var items = await _noticeRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .WhereIF(!isAdmin, x => x.PublisherId == CurrentUser.UserId)
            .WhereIF(isAdmin && query.MineOnly == true, x => x.PublisherId == CurrentUser.UserId)
            .WhereIF(!string.IsNullOrWhiteSpace(query.TargetRole), x => x.TargetRoles.Contains(query.TargetRole!))
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                x => x.Title.Contains(query.Keyword!) || (x.Summary != null && x.Summary.Contains(query.Keyword!)))
            .OrderByDescending(x => x.IsTop)
            .OrderByDescending(x => x.PublishTime)
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<NoticeDto>
        {
            Items = items.Select(ToDto).ToList(),
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>我的通知列表：只返回当前账号角色可见的已发布通知（小程序 / 消息中心用）</summary>
    [Route("/api/notices")]
    [HttpGet]
    public async Task<PagedResult<NoticeDto>> GetMyPagedAsync([FromQuery] NoticeQueryInput query)
    {
        var roles = await GetMyRoleCodesAsync();

        var canStudent = roles.Contains(AppConstants.Role.Student);
        var canParent = roles.Contains(AppConstants.Role.Parent);
        var canTeacher = roles.Contains(AppConstants.Role.Teacher);

        RefAsync<int> total = 0;
        var isAdmin = CurrentUser.IsAdmin;
        var uid = CurrentUser.UserId;
        var tid = CurrentUser.TenantId;

        var stmt = _noticeRepo.AsQueryable()
            .Where(x => x.TenantId == tid && x.IsDeleted == false && x.Status == (int)NoticeStatus.Published)
            .Where(x =>
                (canStudent && x.TargetRoles.Contains(AppConstants.Role.Student)) ||
                (canParent && x.TargetRoles.Contains(AppConstants.Role.Parent)) ||
                (canTeacher && x.TargetRoles.Contains(AppConstants.Role.Teacher)))
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                x => x.Title.Contains(query.Keyword!) || (x.Summary != null && x.Summary.Contains(query.Keyword!)));

        // 防止教师跨班通知泄露：对非管理员用户，若通知存在站内信扇出记录，则仅对被扇出的接收人或发布人本人可见
        if (!isAdmin)
        {
            stmt = stmt.Where(x =>
                x.PublisherId == uid ||
                !SqlFunc.Subqueryable<Message>()
                    .Where(m => m.TenantId == tid && m.RelatedType == (int)RelatedType.Notice && m.RelatedId == x.Id && m.IsDeleted == false)
                    .Any() ||
                SqlFunc.Subqueryable<Message>()
                    .Where(m => m.TenantId == tid && m.RelatedType == (int)RelatedType.Notice && m.RelatedId == x.Id && m.UserId == uid && m.IsDeleted == false)
                    .Any());
        }

        var items = await stmt
            .OrderByDescending(x => x.IsTop)
            .OrderByDescending(x => x.PublishTime)
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<NoticeDto>
        {
            Items = items.Select(ToDto).ToList(),
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/notices/{id:long}")]
    [HttpGet]
    public async Task<NoticeDto> GetAsync(long id)
    {
        var notice = await _noticeRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("通知不存在或已撤回");

        var roles = await GetMyRoleCodesAsync();
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        var isPublisher = notice.PublisherId == CurrentUser.UserId;
        var isForMe = SplitRoles(notice.TargetRoles).Any(x => roles.Contains(x));

        if (!isForMe && !isAdmin && !isPublisher)
        {
            throw BusinessException.Forbidden("该通知不在您的可见范围内");
        }

        if (!isAdmin && !isPublisher)
        {
            var hasFanout = await _sqlSugarClient.Queryable<Message>()
                .AnyAsync(m => m.TenantId == CurrentUser.TenantId && m.RelatedType == (int)RelatedType.Notice &&
                               m.RelatedId == notice.Id && m.IsDeleted == false);
            if (hasFanout)
            {
                var received = await _sqlSugarClient.Queryable<Message>()
                    .AnyAsync(m => m.TenantId == CurrentUser.TenantId && m.RelatedType == (int)RelatedType.Notice &&
                                   m.RelatedId == notice.Id && m.UserId == CurrentUser.UserId && m.IsDeleted == false);
                if (!received)
                {
                    throw BusinessException.Forbidden("该通知不在您的可见范围内");
                }
            }
        }

        return ToDto(notice);
    }

    /// <summary>撤回通知（同时把扇出的站内信一并软删，避免点进去提示「通知不存在」）</summary>
    [Route("/api/notices/{id:long}")]
    [HttpDelete]
    [OperationLog("Notice", "Revoke")]
    public async Task<bool> RevokeAsync(long id)
    {
        RequirePublisher();

        var notice = await _noticeRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("通知不存在");

        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && notice.PublisherId != CurrentUser.UserId)
        {
            throw BusinessException.Forbidden("只能撤回自己发布的通知");
        }

        var now = DateTime.UtcNow;

        notice.IsDeleted = true;
        notice.Status = (int)NoticeStatus.Revoked;
        CurrentUser.FillUpdate(notice, CurrentUser.UserId);

        await _noticeRepo.Updateable(notice)
            .UpdateColumns(x => new { x.IsDeleted, x.Status, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        await _messageRepo.Updateable()
            .SetColumns(x => x.IsDeleted == true)
            .SetColumns(x => x.UpdatedTime == now)
            .Where(x => x.TenantId == CurrentUser.TenantId
                        && x.RelatedType == (int)RelatedType.Notice
                        && x.RelatedId == id)
            .ExecuteCommandAsync();

        return true;
    }

    /// <summary>
    /// 改置顶。置顶只影响「顺序」，不改正文也不重新扇出站内信，
    /// 所以单独开一个轻量端点，让发布之后仍能反悔（原先置顶只在发布弹窗里活过一次）。
    /// </summary>
    [Route("/api/notices/{id:long}/top")]
    [HttpPut]
    [OperationLog("Notice", "SetTop")]
    public Task<bool> SetTopNoticeAsync(long id, [FromBody] SetNoticeTopInput input) => SetTopAsync(id, input.IsTop);

    [NonAction]
    public async Task<bool> SetTopAsync(long id, bool isTop)
    {
        RequirePublisher();

        var notice = await _noticeRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("通知不存在或已撤回");

        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && notice.PublisherId != CurrentUser.UserId)
        {
            throw BusinessException.Forbidden("只能置顶自己发布的通知");
        }

        if (notice.IsTop == isTop)
        {
            return true;
        }

        notice.IsTop = isTop;
        CurrentUser.FillUpdate(notice, CurrentUser.UserId);

        await _noticeRepo.Updateable(notice)
            .UpdateColumns(x => new { x.IsTop, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        return true;
    }

    // ------------------------------------------------------------------
    // 内部工具
    // ------------------------------------------------------------------

    /// <summary>只保留受支持的目标角色，并按固定顺序（学生 → 家长 → 老师）去重输出</summary>
    private static List<string> NormalizeTargetRoles(IEnumerable<string>? input)
    {
        var source = (input ?? Enumerable.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return AdminTargetRoles.Where(source.Contains).ToList();
    }

    private static List<string> SplitRoles(string? roles)
        => string.IsNullOrWhiteSpace(roles)
            ? []
            : roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string RoleName(string roleCode) => RoleMeta.TryGetValue(roleCode, out var meta) ? meta.Name : roleCode;

    private async Task<List<string>> GetMyRoleCodesAsync()
    {
        var roles = await _sysUserRoleRepo.AsQueryable()
            .InnerJoin<SysRole>((ur, r) => ur.RoleId == r.Id)
            .Where((ur, r) => ur.UserId == CurrentUser.UserId && ur.IsDeleted == false && r.IsDeleted == false)
            .Select((ur, r) => r.RoleCode)
            .ToListAsync();

        if (roles.Count == 0 && CurrentUser.Roles.Count > 0)
        {
            roles = [.. CurrentUser.Roles];
        }

        return roles;
    }

    /// <summary>发布人显示名：老师优先取老师档案真实姓名，其余取账号昵称</summary>
    private async Task<string> ResolvePublisherNameAsync()
    {
        var realName = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.UserId == CurrentUser.UserId && x.IsDeleted == false)
            .Select(x => x.RealName)
            .FirstAsync();

        if (!string.IsNullOrWhiteSpace(realName))
        {
            return realName;
        }

        var nickname = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.UserId)
            .Select(x => x.Nickname)
            .FirstAsync();

        return string.IsNullOrWhiteSpace(nickname) ? (CurrentUser.Nickname ?? "系统") : nickname;
    }

    /// <summary>解析可见角色对应的接收人账号集合</summary>
    private async Task<List<long>> ResolveReceiverUserIdsAsync(List<string> targetRoles)
    {
        // 1) 已显式分配角色的用户
        var roleUserIds = await _sysUserRoleRepo.AsQueryable()
            .InnerJoin<SysRole>((ur, r) => ur.RoleId == r.Id)
            .Where((ur, r) => ur.TenantId == CurrentUser.TenantId
                              && ur.IsDeleted == false
                              && r.IsDeleted == false
                              && targetRoles.Contains(r.RoleCode))
            .Select((ur, r) => ur.UserId)
            .ToListAsync();

        // 2) 未分配任何角色、按用户主类型兜底命中的用户（登录时后端也按 UserType 兜底发角色）
        var activeUsers = await _sysUserRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId
                        && x.IsDeleted == false
                        && x.Status == (int)CommonStatus.Enabled)
            .Select(x => new { x.Id, x.UserType })
            .ToListAsync();

        var anyRoleUserIds = await _sysUserRoleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.UserId)
            .ToListAsync();

        var roleUserSet = anyRoleUserIds.ToHashSet();
        var targetUserTypes = targetRoles
            .Select(RoleToUserType)
            .Where(x => x.HasValue)
            .Select(x => (int)x!.Value)
            .ToHashSet();

        var activeUserSet = activeUsers.Select(x => x.Id).ToHashSet();
        var activeRoleUserIds = roleUserIds.Where(id => activeUserSet.Contains(id));

        var fallbackUserIds = activeUsers
            .Where(x => !roleUserSet.Contains(x.Id) && targetUserTypes.Contains(x.UserType))
            .Select(x => x.Id);

        var candidates = activeRoleUserIds.Concat(fallbackUserIds).Where(x => x > 0).Distinct().ToList();

        // 教师发布通知仅限发给自己授课课程的在读学生及对应家长，避免跨班全租户群发
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);
        if (!isAdmin && CurrentUser.GetTeacherId().HasValue)
        {
            var teacherId = CurrentUser.GetTeacherId()!.Value;
            var db = _sqlSugarClient;
            var myStudentIds = await db.Queryable<CourseStudent>()
                .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
                .Where((cs, c) => cs.TenantId == CurrentUser.TenantId && cs.IsDeleted == false && c.IsDeleted == false &&
                                  (c.TeacherId == teacherId ||
                                   SqlFunc.Subqueryable<CourseTeacher>()
                                       .Where(ct => ct.CourseId == c.Id && ct.TeacherId == teacherId && ct.IsDeleted == false)
                                       .Any()))
                .Select((cs, c) => cs.StudentId)
                .Distinct()
                .ToListAsync();

            if (myStudentIds.Count == 0)
            {
                return [];
            }

            var allowedUserIds = new HashSet<long>();
            if (targetRoles.Contains(AppConstants.Role.Student))
            {
                var stuUsers = await db.Queryable<Student>()
                    .Where(s => s.TenantId == CurrentUser.TenantId && s.IsDeleted == false &&
                                myStudentIds.Contains(s.Id) && s.UserId.HasValue)
                    .Select(s => s.UserId!.Value)
                    .ToListAsync();
                foreach (var uid in stuUsers) allowedUserIds.Add(uid);
            }

            if (targetRoles.Contains(AppConstants.Role.Parent))
            {
                var parentUsers = await db.Queryable<ParentStudent>()
                    .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
                    .Where((ps, p) => ps.TenantId == CurrentUser.TenantId && ps.IsDeleted == false &&
                                      p.IsDeleted == false && myStudentIds.Contains(ps.StudentId))
                    .Select((ps, p) => p.UserId)
                    .Distinct()
                    .ToListAsync();
                foreach (var uid in parentUsers) allowedUserIds.Add(uid);
            }

            candidates = candidates.Where(id => allowedUserIds.Contains(id)).ToList();
        }

        return candidates;
    }

    private static UserType? RoleToUserType(string roleCode) => roleCode switch
    {
        AppConstants.Role.SuperAdmin => UserType.SuperAdmin,
        AppConstants.Role.TenantAdmin => UserType.TenantAdmin,
        AppConstants.Role.Teacher => UserType.Teacher,
        AppConstants.Role.Student => UserType.Student,
        AppConstants.Role.Parent => UserType.Parent,
        _ => null
    };

    private NoticeDto ToDto(Notice notice)
    {
        var roles = SplitRoles(notice.TargetRoles);
        var isAdmin = CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin);

        return new NoticeDto
        {
            Id = notice.Id,
            Title = notice.Title,
            Content = notice.Content,
            Summary = notice.Summary,
            TargetRoles = roles,
            TargetRoleText = string.Join('、', roles.Select(RoleName)),
            PublisherId = notice.PublisherId,
            PublisherName = notice.PublisherName,
            PublisherRole = notice.PublisherRole,
            PublisherRoleName = RoleName(notice.PublisherRole),
            IsTop = notice.IsTop,
            Status = notice.Status,
            StatusName = notice.Status == (int)NoticeStatus.Published ? "已发布" : "已撤回",
            ReceiverCount = notice.ReceiverCount,
            PublishTime = notice.PublishTime,
            CreatedTime = notice.CreatedTime,
            CanDelete = isAdmin || notice.PublisherId == CurrentUser.UserId,
            IsForMe = roles.Any(x => CurrentUser.Roles.Contains(x))
        };
    }

    // ------------------------------------------------------------------
    // 富文本 → 纯文本
    // ------------------------------------------------------------------

    private static readonly Regex TagRegex = new("<[^>]+>", RegexOptions.Compiled);

    /// <summary>块级标签：剥离时保留一个空格，避免「这是富文本正文」被粘成一句话</summary>
    private static readonly Regex BlockTagRegex = new(
        @"</?(p|div|br|li|ul|ol|h[1-6]|tr|td|th|table|blockquote|section|article|pre|hr)\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>剥离 HTML 标签得到纯文本（用于摘要与站内信预览）</summary>
    private static string StripHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        // 先处理块级标签（换成空格做分词），再把剩余行内标签直接删掉（不加空格，避免「富 文本」）
        var text = BlockTagRegex.Replace(html, " ");
        text = TagRegex.Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        return WhitespaceRegex.Replace(text, " ").Trim();
    }

    private static string BuildSummary(string? html, int maxLength = 120)
    {
        var text = StripHtml(html);
        if (text.Length <= maxLength)
        {
            return text;
        }

        var builder = new StringBuilder(text[..maxLength]);
        builder.Append('…');
        return builder.ToString();
    }

    /// <summary>清洗公告富文本中的高危脚本/事件处理器，防止存储型 XSS</summary>
    private static string SanitizeHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var cleaned = Regex.Replace(html, @"<(script|iframe|object|embed|style)[^>]*?>.*?</\1>", string.Empty, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        cleaned = Regex.Replace(cleaned, @"<(script|iframe|object|embed)[^>]*?/?>", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\son[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"javascript\s*:", string.Empty, RegexOptions.IgnoreCase);
        return cleaned.Trim();
    }
}
