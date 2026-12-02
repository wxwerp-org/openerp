using System.Globalization;
using System.Text.Json;

namespace OpenERP.Api.Orders.Sources;

/// <summary>平台接口响应的宽松读取：字段可能缺失、类型可能是字符串或数字、单元素可能是对象而不是数组。</summary>
internal static class AgentJson
{
    /// <summary>旺销王对部分平台把平台响应作为 JSON 文本放在 content 里，这里还原成对象。</summary>
    public static JsonElement? Parse(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.String)
            return content;
        try
        {
            using var document = JsonDocument.Parse(content.GetString()!);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    /// <summary>在对象树里按名称取第一个出现的节点（XML 转 JSON 的响应层级不固定）。</summary>
    public static JsonElement Find(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out var direct))
                return direct;
            foreach (var property in element.EnumerateObject())
                if (Find(property.Value, name) is { ValueKind: not JsonValueKind.Undefined } found)
                    return found;
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (Find(item, name) is { ValueKind: not JsonValueKind.Undefined } found)
                    return found;
        }

        return default;
    }

    /// <summary>数组取全部元素；对象视为单元素数组（XML 转 JSON 时单个子节点不会成为数组）。</summary>
    public static List<JsonElement> Items(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => [.. element.EnumerateArray()],
        JsonValueKind.Object => [element],
        _ => []
    };

    public static List<JsonElement> Elements(JsonElement element, string name) => Items(Child(element, name));

    public static string? Text(JsonElement element, string name) => Scalar(Child(element, name));

    public static string? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };

    public static decimal? Money(JsonElement element, string name) =>
        Text(element, name) is { } text && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    public static int? Int(JsonElement element, string name) =>
        Text(element, name) is { } text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    public static bool? Flag(JsonElement element, string name)
    {
        var value = Child(element, name);
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
    }

    public static string FieldNames(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? string.Join(',', element.EnumerateObject().Select(property => property.Name)) : element.ValueKind.ToString();

    public static void Add(List<OrderDetail> details, string label, string? value, string group)
    {
        if (!string.IsNullOrWhiteSpace(value))
            details.Add(new(label, value.Trim(), group));
    }

    public static string? Serialize(List<OrderDetail> details) => details.Count == 0
        ? null
        : JsonSerializer.Serialize(details, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static OrderTimeValue? TimeValue(string? raw, string source) =>
        string.IsNullOrWhiteSpace(raw) ? null : new OrderTimeValue(raw.Trim(), source);
}
