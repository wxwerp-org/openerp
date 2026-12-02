using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpResult;

namespace OpenERP.Api.Orders.Sources;

/// <summary>平台订单来源共用的 JSON 读取工具：平台字段可能缺失、类型不稳定（数字/字符串），读取时一律宽松处理。</summary>
internal static class PlatformJson
{
    /// <summary>旺销王返回的平台响应 <c>content</c> 可能是 JSON 文本，也可能已是对象；统一成对象。</summary>
    public static OpResult<JsonElement> Unwrap(JsonElement content, string errorMessage)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var embedded = JsonDocument.Parse(content.GetString() ?? "");
                content = embedded.RootElement.Clone();
            }
            catch (JsonException)
            {
                return OpResults.Err(errorMessage);
            }
        }

        return content.ValueKind == JsonValueKind.Object ? content : OpResults.Err(errorMessage);
    }

    public static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var child) ? child : default;

    public static List<JsonElement> Array(JsonElement element, string name) =>
        Child(element, name) is { ValueKind: JsonValueKind.Array } items ? [.. items.EnumerateArray()] : [];

    public static string FieldNames(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? string.Join(',', element.EnumerateObject().Select(property => property.Name)) : element.ValueKind.ToString();

    public static string? Text(JsonElement element, string name) =>
        Child(element, name) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            }
            : null;

    public static decimal? Decimal(JsonElement element, string name) =>
        Text(element, name) is { } text && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    /// <summary>非负整数；平台把数量写成 <c>1.0</c> 这类整数值的小数时也接受，带小数部分（如 1.5）或负数视为没有。</summary>
    public static int? Number(JsonElement element, string name)
    {
        if (Text(element, name) is not { } text)
            return null;

        if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number;

        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && value >= 0 && value <= int.MaxValue && value == decimal.Truncate(value)
                ? (int)value
                : null;
    }

    /// <summary>平台时间为 10 位秒级时间戳（兼容 13 位毫秒级，换算成秒）；0、负数及其他长度视为没有。</summary>
    public static long? EpochSeconds(JsonElement element, string name) =>
        Text(element, name) is { } raw && raw.All(char.IsAsciiDigit) && long.TryParse(raw, CultureInfo.InvariantCulture, out var value)
            ? raw.Length switch { 10 => value, 13 => value / 1000, _ => null }
            : null;

    public static OrderTimeValue? Seconds(JsonElement element, string name, string source) =>
        EpochSeconds(element, name) is { } seconds ? new OrderTimeValue(seconds.ToString(CultureInfo.InvariantCulture), source) : null;

    public static string? SecondsText(JsonElement element, string name) =>
        EpochSeconds(element, name) is { } seconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : null;

    public static void Add(List<OrderDetail> details, string label, string? value, string group)
    {
        if (!string.IsNullOrWhiteSpace(value))
            details.Add(new(label, value.Trim(), group));
    }

    public static string? Serialize(List<OrderDetail> details) =>
        details.Count == 0
            ? null
            : JsonSerializer.Serialize(details, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
