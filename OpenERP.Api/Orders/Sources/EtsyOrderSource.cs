using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Etsy（旺销王平台 Etsy，agent <c>etsy</c>）店铺的订单：只传店铺 Sid，授权（含访问令牌刷新）由旺销王托管。
/// 订单就是 Etsy 的收据（receipt）：<c>GET /v3/application/shops/{shop_id}/receipts</c>，<c>shop_id</c> 由旺销王按店铺授权自动填入，
/// <c>method</c> 必填（同一路径在 Etsy 上对应多个 HTTP 方法）。用 <c>limit</c>（最大 100）与 <c>offset</c> 翻页，
/// <c>min_created</c>/<c>max_created</c>（秒级时间戳）取最近 90 天；列表每张收据已含商品行（<c>transactions</c>），不再逐单读取详情。
/// 金额是整数加除数（<c>amount</c> / <c>divisor</c>）。参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/etsy/get-shop-receipts</c>）。
/// </summary>
public sealed class EtsyOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<EtsyOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Etsy";

    private const string AgentPlatform = "etsy";
    private const string ListApi = "/v3/application/shops/{shop_id}/receipts";
    private const int PageSize = 100;
    private const int LookbackDays = 90;
    private const string TimeSource = "Etsy";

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
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var read = 0;
        for (var offset = 0; ; offset += PageSize)
        {
            var parameters = new Dictionary<string, string>
            {
                ["limit"] = PageSize.ToString(CultureInfo.InvariantCulture),
                ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                // 创建时间区间为秒级时间戳。
                ["min_created"] = start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ["max_created"] = end.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ["sort_on"] = "created",
                ["sort_order"] = "desc"
            };
            var response = await agent.InvokeAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken, "get");
            if (response.IsErr)
                return response.Error;

            var content = response.Value;
            // 兼容把平台响应作为 JSON 文本放在 content 里的情形。
            if (content.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var document = JsonDocument.Parse(content.GetString()!);
                    content = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return OpResults.Err("Etsy 订单列表响应格式不正确。");
                }
            }

            if (content.ValueKind != JsonValueKind.Object)
                return OpResults.Err("Etsy 订单列表响应格式不正确。");
            // Etsy 报错体形如 {"error":"原因"}，没有 results。
            if (!content.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return OpResults.Err(
                    (Text(content, "error") ?? Text(content, "message")) is { } message
                        ? $"Etsy 订单列表查询失败：{message}"
                        : "Etsy 订单列表响应格式不正确。");

            var total = Number(content, "count") ?? 0;
            var rows = results.EnumerateArray().ToList();
            foreach (var row in rows)
            {
                var id = Text(row, "receipt_id");
                // 翻页期间有新订单进来会让偏移错位，同一张收据可能再次出现。
                if (id is not null && !seen.Add(id))
                    continue;

                read++;
                var order = ToSnapshot(row, id, shop, out var reason);
                if (order is null)
                {
                    skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                    logger?.LogWarning("Etsy 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(row));
                }
                else
                    orders.Add(order);
            }

            report?.Invoke(new("pages", Math.Max(total, read), read, read));
            if (rows.Count < PageSize || (total > 0 && offset + rows.Count >= total))
                break;
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, string? orderId, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        if (orderId is null)
        {
            skipReason = "列表缺少订单号";
            return null;
        }

        var transactions = Array(row, "transactions");
        var lines = new List<OrderLineSnapshot>();
        foreach (var item in transactions)
        {
            var quantity = Number(item, "quantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            var price = Child(item, "price");
            lines.Add(new(Text(item, "listing_id"), Text(item, "transaction_id"), Text(item, "product_id"), Text(item, "sku"),
                quantity.Value, null, null, Text(item, "title"), null, Specs(item),
                Money(price), Text(price, "currency_code"), null, LineDetails(item)));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var statusCode = Text(row, "status");
        var shipped = Bool(row, "is_shipped") == true;
        var status = StatusText(statusCode, shipped);
        var total = Child(row, "grandtotal");
        var shipments = Array(row, "shipments");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(
                Seconds(row, "created_timestamp") ?? Seconds(row, "create_timestamp"),
                Earliest(transactions, "paid_timestamp"),
                Earliest(shipments, "shipment_notification_timestamp") ?? Earliest(transactions, "shipped_timestamp"),
                Earliest(Array(row, "refunds"), "created_timestamp")),
            [new PlatformOrderSnapshot(orderId, shop.Sid, statusCode, status)], lines,
            Buyer: Text(row, "name"), TotalAmount: Money(total), TotalCurrency: Text(total, "currency_code"),
            Logistics: shipments.Select(shipment => Text(shipment, "carrier_name")).FirstOrDefault(name => name is not null),
            Details: OrderDetails(row, shipments));
    }

    /// <summary>收据状态（<c>status</c>：paid、completed、open、payment processing、canceled）；已付款的按是否已发货区分。</summary>
    private static string StatusText(string? status, bool shipped) => status switch
    {
        "paid" => shipped ? "已发货" : "待发货",
        "completed" => "已完成",
        "open" => "待付款",
        "payment processing" => "付款处理中",
        "canceled" => "已取消",
        null => "未知",
        _ => status
    };

    private static string? Specs(JsonElement transaction)
    {
        var parts = Array(transaction, "variations")
            .Select(variation => Text(variation, "formatted_value") is { } value
                ? Text(variation, "formatted_name") is { } name ? $"{name}: {value}" : value
                : null)
            .Where(part => part is not null);
        var text = string.Join(" / ", parts);
        return text.Length == 0 ? null : text;
    }

    private static string? OrderDetails(JsonElement row, List<JsonElement> shipments)
    {
        var details = new List<OrderDetail>();
        Add(details, "买家国家", Text(row, "country_iso"), "buyer");
        Add(details, "收货地址", Text(row, "formatted_address")?.ReplaceLineEndings(" "), "buyer");
        Add(details, "支付方式", Text(row, "payment_method"), "payment");
        Add(details, "商品小计", MoneyText(Child(row, "subtotal")), "payment");
        Add(details, "运费", MoneyText(Child(row, "total_shipping_cost")), "payment");
        Add(details, "税费", MoneyText(Child(row, "total_tax_cost")), "payment");
        Add(details, "VAT", MoneyText(Child(row, "total_vat_cost")), "payment");
        Add(details, "折扣", MoneyText(Child(row, "discount_amt")), "payment");
        Add(details, "是否礼品", Bool(row, "is_gift") == true ? "是" : null, "status");
        Add(details, "买家留言", Text(row, "message_from_buyer"), "other");
        Add(details, "运单号", string.Join('、', shipments.Select(shipment => Text(shipment, "tracking_code")).Where(code => code is not null)), "logistics");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "运费", MoneyText(Child(item, "shipping_cost")), "payment");
        Add(details, "发货方式", Text(item, "shipping_method"), "logistics");
        Add(details, "最晚发货日期", Seconds(item, "expected_ship_date") is { } shipDate ? SecondsText(shipDate.Raw) : null, "time");
        Add(details, "数字商品", Bool(item, "is_digital") == true ? "是" : null, "other");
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

    /// <summary>金额为整数加除数：<c>amount / divisor</c>；除数缺失或为 0 时不记录。</summary>
    private static decimal? Money(JsonElement money) =>
        Decimal(money, "amount") is { } amount && Decimal(money, "divisor") is { } divisor and > 0 ? amount / divisor : null;

    private static string? MoneyText(JsonElement money) =>
        Money(money) is { } value
            ? string.Create(CultureInfo.InvariantCulture, $"{value:0.00####} {Text(money, "currency_code")}").TrimEnd()
            : null;

    private static OrderTimeValue? Seconds(JsonElement element, string name) =>
        Text(element, name) is { Length: 10 } raw && raw.All(char.IsAsciiDigit) ? new OrderTimeValue(raw, TimeSource) : null;

    private static string? SecondsText(string raw) =>
        long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : null;

    /// <summary>取一组元素里最早的时间戳（Etsy 的时间为 10 位秒级，字符串排序即时间排序）。</summary>
    private static OrderTimeValue? Earliest(List<JsonElement> elements, string name) =>
        elements.Select(element => Seconds(element, name)).Where(value => value is not null)
            .OrderBy(value => value!.Raw, StringComparer.Ordinal).FirstOrDefault();

    private static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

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
        Text(element, name) is { } text && decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static bool? Bool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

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
