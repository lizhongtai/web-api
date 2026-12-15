namespace web_core_V2.Core.Common.Extensions;

public static class DateTimeExtensions
{
    private static readonly Lazy<TimeZoneInfo> ChinaTimeZoneLazy = new(() =>
    {
        foreach (var id in new[] { "Asia/Shanghai", "China Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "China Standard Time", "China Standard Time");
    });

    /// <summary>中国标准时间（UTC+8，兼容 Linux IANA 与 Windows 时区 ID）</summary>
    public static TimeZoneInfo ChinaTimeZone => ChinaTimeZoneLazy.Value;

    /// <summary>
    /// 将客户端/排课规则输入的无时区业务本地钟面时间统一转为 UTC。
    /// 若输入已带 Utc 标记则原样返回；若为 Local 则转 UTC；若为 Unspecified 则按业务本地时区转 UTC。
    /// </summary>
    public static DateTime ToUtc(this DateTime value) => LocalInputToUtc(value);

    public static DateTime? ToUtc(this DateTime? value) => value.HasValue ? value.Value.LocalInputToUtc() : null;

    /// <summary>显式语义：客户端无时区输入按业务时区（UTC+8）转 UTC</summary>
    public static DateTime LocalInputToUtc(this DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), ChinaTimeZone)
        };

    /// <summary>显式语义：数据库读出的无时区时间戳标记为 UTC（不做时区偏移）</summary>
    public static DateTime AssumeUtc(this DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

    /// <summary>将 UTC 时间转为中国标准时间（UTC+8），用于定时任务与按自然日聚合</summary>
    public static DateTime ToChinaTime(this DateTime value) =>
        TimeZoneInfo.ConvertTimeFromUtc(value.AssumeUtc(), ChinaTimeZone);

    public static DateTime StartOfDay(this DateTime value) => value.Date;

    public static DateTime EndOfDay(this DateTime value) => value.Date.AddDays(1).AddTicks(-1);

    /// <summary>由 "18:00" 生成指定日期的 DateTime</summary>
    public static DateTime Combine(DateTime date, TimeSpan timeOfDay) => date.Date.Add(timeOfDay);

    public static TimeSpan ParseTime(string value) => TimeSpan.Parse(value);

    public static string ToShortDate(this DateTime value) => value.ToString("yyyy-MM-dd");

    public static string ToShortTime(this DateTime value) => value.ToString("HH:mm");

    public static string ToRangeLabel(this DateTime start, DateTime end) =>
        $"{start:yyyy-MM-dd HH:mm}~{end:HH:mm}";
}
