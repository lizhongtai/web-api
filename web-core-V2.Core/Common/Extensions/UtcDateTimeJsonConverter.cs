using System.Text.Json;
using System.Text.Json.Serialization;

namespace web_core_V2.Core.Common.Extensions;

/// <summary>
/// 让所有 <see cref="DateTime"/> / <see cref="DateTime?"/> 都以 UTC（带 <c>Z</c>）输出。
///
/// 背景：doc 44.1 约定「时间字段后端统一 UTC」，但数据库（<c>datetime2</c>）读回来的
/// <see cref="DateTime"/> 是 <see cref="DateTimeKind.Unspecified"/>，
/// System.Text.Json 默认不写时区后缀；前端（dayjs）会把这种"朴素"字符串按**本地时间**解析，
/// 于是时间显示比实际早 8 小时（UTC+8）。而 <c>DateTime.UtcNow</c> 生成的值本身带 Z，
/// 导致同一个接口里两种格式混用（如排课时间不带 Z、签到时间带 Z）。
///
/// 处理方式：
/// <list type="bullet">
/// <item><see cref="DateTimeKind.Utc"/>：原样输出（带 Z）；</item>
/// <item><see cref="DateTimeKind.Local"/>：转成 UTC 后输出；</item>
/// <item><see cref="DateTimeKind.Unspecified"/>：按约定视为 UTC，补 Z 输出。</item>
/// </list>
/// 反序列化不做任何转换（保持入参原样，写库仍是 doc 44.1 的 UTC 约定）。
/// </summary>
public sealed class UtcDateTimeJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetDateTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

        writer.WriteStringValue(utc);
    }
}
