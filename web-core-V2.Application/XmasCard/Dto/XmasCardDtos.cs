namespace web_core_V2.Application.XmasCard.Dto;

/// <summary>发送邮箱验证码入参</summary>
public sealed class SendXmasCodeInput
{
    public string Email { get; set; } = string.Empty;
}

/// <summary>发送邮箱验证码出参</summary>
public sealed class SendXmasCodeOutput
{
    public int CooldownSeconds { get; set; }

    public string Message { get; set; } = string.Empty;
}

/// <summary>邮箱验证码登录/注册入参</summary>
public sealed class XmasAuthInput
{
    public string Email { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;
}

/// <summary>圣诞贺卡用户信息</summary>
public sealed class XmasUserDto
{
    public long Id { get; set; }

    public string Email { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

/// <summary>邮箱验证码登录/注册出参</summary>
public sealed class XmasAuthOutput
{
    public string Token { get; set; } = string.Empty;

    public XmasUserDto User { get; set; } = new();
}

/// <summary>根据邮箱查询用户昵称出参</summary>
public sealed class XmasUserLookupOutput
{
    public bool Exists { get; set; }

    public string? Name { get; set; }
}

/// <summary>创建并寄送圣诞贺卡入参</summary>
public sealed class CreateXmasCardInput
{
    public string RecipientEmail { get; set; } = string.Empty;

    public int TreeIndex { get; set; }

    public string WishText { get; set; } = string.Empty;

    public bool IsAnonymous { get; set; }
}

/// <summary>创建并寄送圣诞贺卡出参</summary>
public sealed class CreateXmasCardOutput
{
    public string Code { get; set; } = string.Empty;

    public string ShareUrl { get; set; } = string.Empty;

    public bool IsAnonymous { get; set; }
}

/// <summary>公开查看圣诞贺卡详情出参</summary>
public sealed class XmasCardDetailOutput
{
    public string Code { get; set; } = string.Empty;

    public int TreeIndex { get; set; }

    public string WishText { get; set; } = string.Empty;

    public bool IsAnonymous { get; set; }

    public string? SenderName { get; set; }

    public string? SenderEmail { get; set; }

    public DateTime CreatedAt { get; set; }
}
