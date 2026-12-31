namespace web_core_V2.Application.Festival.Dto;

public sealed class NewYear2027GreetingDto
{
    public bool Enabled { get; set; }

    public bool CanManage { get; set; }

    public bool IsTargetYear { get; set; }

    public bool ShouldAutoPopup { get; set; }

    public string VideoUrl { get; set; } = string.Empty;

    public string Title { get; set; } = "2027 元旦快乐";

    public string Subtitle { get; set; } = "岁启新章 · 万事胜意";

    public string Blessing { get; set; } = "新的一年，愿每一份认真耕耘都被温柔看见，愿课堂常有星光与笑声。祝各位老师、同学与家长 2027 元旦快乐，岁岁常安，万事顺遂！";

    public string ReplayHint { get; set; } = "点击首页右上角元旦图标，可随时再次打开祝福视频";

    public string ServerDate { get; set; } = string.Empty;

    public int ServerYear { get; set; }
}

public sealed class UpdateNewYear2027GreetingInput
{
    public bool Enabled { get; set; }
}
