using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 TikTok Shop 订单：只传店铺 Sid，店铺授权与 <c>shop_cipher</c> 由旺销王托管。
/// 订单列表接口 <c>/order/202309/orders/search</c> 已包含商品行（每个商品件一行），不再逐单读取详情。
/// 参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/tiktok/get-order-list-202309</c>），以真实返回为准。
/// </summary>
public sealed class TikTokOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<TikTokOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "TikTok";

    private const string AgentPlatform = "tiktok";
    private const string ListApi = "/order/202309/orders/search";
    private const int PageSize = 100;
    private const int LookbackDays = 90;
    private const string TimeSource = "TikTok";
    private const int MaxPages = 1000;

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;

        var accessToken = token.Value;
        report?.Invoke(new("pages", 0, 0, 0));
        var end = time.GetUtcNow();
        var start = end.AddDays(-LookbackDays);

        var skipped = new Dictionary<string, int>();
        var orders = new List<OrderSnapshot>();
        var total = 0;
        var read = 0;
        string? pageToken = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var query = new Dictionary<string, object> { ["page_size"] = PageSize, ["sort_field"] = "create_time", ["sort_order"] = "DESC" };
            if (pageToken is not null)
                query["page_token"] = pageToken;
            var parameters = new Dictionary<string, object>
            {
                ["query"] = query,
                ["body"] = new Dictionary<string, object>
                {
                    ["create_time_ge"] = start.ToUnixTimeSeconds(),
                    ["create_time_lt"] = end.ToUnixTimeSeconds()
                }
            };
            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken,
                cancellationToken, "post");
            if (response.IsErr)
                return response.Error;

            using var parsed = Content(response.Value);
            var content = parsed?.RootElement ?? response.Value;
            if (content.ValueKind != JsonValueKind.Object)
                return OpResults.Err("TikTok 订单列表响应格式不正确。");
            var code = Number(content, "code");
            if (code is not null and not 0)
                return OpResults.Err($"TikTok 订单列表查询失败：{Text(content, "message") ?? code.ToString()}");
            if (!content.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return OpResults.Err("TikTok 订单列表响应缺少 data。");

            total = Number(data, "total_count") ?? total;
            var rows = Array(data, "orders");
            foreach (var row in rows)
            {
                read++;
                var order = ToSnapshot(row, shop, out var reason);
                if (order is null)
                {
                    skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                    logger?.LogWarning("TikTok 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(row));
                }
                else
                    orders.Add(order);
            }

            report?.Invoke(new("pages", Math.Max(total, read), read, read));
            pageToken = Text(data, "next_page_token");
            if (rows.Count == 0 || pageToken is null)
                break;
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    /// <summary>旺销王返回的平台响应 <c>content</c> 可能是 JSON 文本，也可能已是对象；是文本时解析后使用。</summary>
    private static JsonDocument? Content(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return JsonDocument.Parse(content.GetString() ?? "");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var orderId = Text(row, "id");
        if (orderId is null)
        {
            skipReason = "列表缺少订单号";
            return null;
        }

        // 平台每个商品件一行（各有行 ID），按 SKU 合并成数量。
        var lines = new List<OrderLineSnapshot>();
        foreach (var group in Array(row, "line_items").GroupBy(item => (Text(item, "sku_id"), Text(item, "seller_sku"))))
        {
            var first = group.First();
            var currency = Text(first, "currency");
            lines.Add(new(Text(first, "product_id"), null, group.Key.Item1, group.Key.Item2, group.Count(), null, null,
                Text(first, "product_name"), StableImageUrl(Text(first, "sku_image")), Text(first, "sku_name"),
                Decimal(first, "sale_price"), currency, Text(first, "shipping_provider_name"), LineDetails(first)));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        row.TryGetProperty("payment", out var payment);
        var status = Text(row, "status") ?? "未知";
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(Seconds(row, "create_time"), Seconds(row, "paid_time"), Seconds(row, "rts_time"), null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, status, null)], lines,
            Buyer: row.TryGetProperty("recipient_address", out var address) ? Text(address, "name") ?? Text(row, "user_id") : Text(row, "user_id"),
            TotalAmount: Decimal(payment, "total_amount"), TotalCurrency: Text(payment, "currency"),
            Logistics: Text(row, "shipping_provider") ?? Text(row, "delivery_option_name"),
            Details: OrderDetails(row));
    }

    /// <summary>
    /// TikTok 图片地址的查询串里有 <c>idc</c>（CDN 机房，每次读取可能不同）。它不属于图片身份，保留会让同一订单每次同步都被当成已变化，因此去掉。
    /// </summary>
    private static string? StableImageUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return url;

        var stable = System.Text.RegularExpressions.Regex.Replace(url, @"([?&])idc=[^&]*&?", "$1");
        return stable.TrimEnd('?', '&');
    }

    private static string? OrderDetails(JsonElement row)
    {
        var details = new List<OrderDetail>();
        Add(details, "履约类型", Text(row, "fulfillment_type"), "logistics");
        Add(details, "配送方式", Text(row, "shipping_type"), "logistics");
        Add(details, "运单号", Text(row, "tracking_number"), "logistics");
        Add(details, "支付方式", Text(row, "payment_method_name"), "payment");
        Add(details, "买家留言", Text(row, "buyer_message"), "buyer");
        Add(details, "卖家备注", Text(row, "seller_note"), "other");
        Add(details, "取消原因", Text(row, "cancel_reason"), "status");
        Add(details, "更新时间", SecondsText(row, "update_time"), "time");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "商品状态", Text(item, "display_status"), "status");
        Add(details, "包裹状态", Text(item, "package_status"), "status");
        Add(details, "运单号", Text(item, "tracking_number"), "logistics");
        return Serialize(details);
    }

    private static void Add(List<OrderDetail> details, string label, string? value, string group)
    {
        if (!string.IsNullOrWhiteSpace(value))
            details.Add(new(label, value.Trim(), group));
    }

    private static string? Serialize(List<OrderDetail> details) =>
        details.Count == 0
            ? null
            : JsonSerializer.Serialize(details, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static OrderTimeValue? Seconds(JsonElement element, string name) =>
        Text(element, name) is { Length: 10 } raw && raw.All(char.IsAsciiDigit) ? new OrderTimeValue(raw, TimeSource) : null;

    private static string? SecondsText(JsonElement element, string name) =>
        Text(element, name) is { Length: 10 } raw && long.TryParse(raw, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : null;

    private static List<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array
            ? [.. items.EnumerateArray()]
            : [];

    private static string FieldNames(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object ? string.Join(',', element.EnumerateObject().Select(property => property.Name)) : element.ValueKind.ToString();

    private static string? Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static decimal? Decimal(JsonElement element, string name) =>
        Text(element, name) is { } text && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static int? Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
            _ => null
        };
    }
}
