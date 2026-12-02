using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Wish（旺销王平台 Wish，agent <c>wish</c>）店铺的订单：只传店铺 Sid，授权由旺销王托管。
/// Wish v3 订单列表 <c>GET /api/v3/orders</c> 只有 <c>limit</c> 和时间区间，没有页码、偏移或游标（旺销王自己的同步也只取一页 50 条）。
/// 来源按放单时间（<c>released_at</c>）倒序读取：一页满了就把区间上限收缩到这一页最早的放单时间，继续读更早的订单，
/// 按订单 <c>id</c> 去重；某一页全是已读订单（同一时刻的订单超过一页）时无法继续推进，记录警告并停止。
/// 一条记录就是一张订单、一个商品行（<c>product_information</c>），数量与金额在 <c>order_payment.general_payment_details</c>。
/// 平台时间为 ISO 8601 UTC 文本，统一成 <c>yyyy-MM-ddTHH:mm:ssZ</c> 保存。
/// 参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/wish/get-multiple-orders</c>）。
/// </summary>
public sealed class WishOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<WishOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Wish";

    private const string AgentPlatform = "wish";
    private const string ListApi = "/api/v3/orders";
    // 旺销王自己的 Wish 同步使用 limit=50，沿用已验证的取值。
    private const int PageSize = 50;
    private const int LookbackDays = 90;
    private const string TimeSource = "Wish";

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;

        var accessToken = token.Value;
        report?.Invoke(new("pages", 0, 0, 0));
        var now = time.GetUtcNow();
        var start = now.AddDays(-LookbackDays);
        var windowEnd = now;

        var skipped = new Dictionary<string, int>();
        var orders = new List<OrderSnapshot>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var read = 0;
        while (true)
        {
            var parameters = new Dictionary<string, string>
            {
                ["limit"] = PageSize.ToString(CultureInfo.InvariantCulture),
                ["released_at_min"] = IsoParameter(start),
                ["released_at_max"] = IsoParameter(windowEnd),
                ["sort_by"] = "released_at.desc"
            };
            var response = await agent.InvokeAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken, "get");
            if (response.IsErr)
                return response.Error;

            var content = response.Value;
            // 旺销王的 Wish 代理一般返回对象；兼容把平台响应作为 JSON 文本放在 content 里的情形。
            if (content.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var document = JsonDocument.Parse(content.GetString()!);
                    content = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return OpResults.Err("Wish 订单列表响应格式不正确。");
                }
            }

            if (content.ValueKind != JsonValueKind.Object)
                return OpResults.Err("Wish 订单列表响应格式不正确。");
            // 平台报错时 code 非 0，message 是原因；成功时 code 为 0（兼容没有 code 字段）。
            if (Number(content, "code") is { } code and not 0)
                return OpResults.Err($"Wish 订单列表查询失败：{Text(content, "message") ?? code.ToString(CultureInfo.InvariantCulture)}");
            if (!content.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return OpResults.Err(
                    Text(content, "message") is { } message ? $"Wish 返回错误：{message}" : "Wish 订单列表响应格式不正确。");

            var rows = data.EnumerateArray().ToList();
            var added = 0;
            DateTimeOffset? oldest = null;
            foreach (var row in rows)
            {
                if (ReleasedAt(row) is { } released && (oldest is null || released < oldest))
                    oldest = released;
                var id = Text(row, "id");
                if (id is not null && !seen.Add(id))
                    continue;

                added++;
                read++;
                var order = ToSnapshot(row, id, shop, out var reason);
                if (order is null)
                {
                    skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                    logger?.LogWarning("Wish 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(row));
                }
                else
                    orders.Add(order);
            }

            // 平台没有总数，进度的总数随已读数增长。
            report?.Invoke(new("pages", read, read, read));
            if (rows.Count < PageSize)
                break;
            if (added == 0 || oldest is null || oldest >= windowEnd)
            {
                logger?.LogWarning("Wish 订单 {Sid} 同一时刻的订单超过一页（{Size}），无法继续向前翻页，已读 {Read} 张", shop.Sid, PageSize, read);
                break;
            }

            // 区间上限含边界：与这一页最早订单同一时刻的其余订单会再读到，由 id 去重。
            windowEnd = oldest.Value;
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

        row.TryGetProperty("product_information", out var product);
        var payment = Child(Child(row, "order_payment"), "general_payment_details");
        var quantity = Number(payment, "product_quantity");
        if (quantity is null or < 0)
        {
            skipReason = "商品数量格式不正确";
            return null;
        }

        var price = Child(payment, "product_price");
        var line = new OrderLineSnapshot(Text(product, "id"), orderId, Text(product, "variation_id"), Text(product, "sku"),
            quantity.Value, null, null, Text(product, "name"), Text(product, "variation_image_url"),
            Specs(product), Decimal(price, "amount"), Text(price, "currency_code"), null, LineDetails(row));

        var state = Text(row, "state");
        var status = StatusText(state);
        var shipping = Child(Child(row, "full_address"), "shipping_detail");
        var paid = Child(Child(payment, "customer_paid_prices_detail"), "total");
        var income = Child(payment, "payment_total");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(Iso(row, "released_at"), null, Dispatched(row), Refunded(row)),
            [new PlatformOrderSnapshot(orderId, shop.Sid, state, status)], [line],
            IncomeCost: Decimal(income, "amount"), IncomeCurrency: Text(income, "currency_code"),
            Buyer: Text(shipping, "name"), TotalAmount: Decimal(paid, "amount"), TotalCurrency: Text(paid, "currency_code"),
            Logistics: Array(row, "tracking_information").Select(info => Text(Child(info, "shipping_provider"), "name")).FirstOrDefault(name => name is not null),
            Details: OrderDetails(row, shipping));
    }

    private static string StatusText(string? state) => state switch
    {
        "APPROVED" => "待发货",
        "SHIPPED" => "已发货",
        "REFUNDED" => "已退款",
        "REQUIRE_REVIEW" => "平台审核中",
        "DECLINED" => "支付异常",
        null => "未知",
        _ => state
    };

    private static string? Specs(JsonElement product)
    {
        var parts = new[] { Text(product, "color"), Text(product, "size") }.Where(part => part is not null);
        var text = string.Join(" / ", parts);
        return text.Length == 0 ? null : text;
    }

    /// <summary>发货时间取最早的 <c>MARK_SHIPPED</c> 里程碑；没有则不记录。</summary>
    private static OrderTimeValue? Dispatched(JsonElement row) =>
        Array(row, "fulfillment_records")
            .Where(record => Text(record, "event_type") == "MARK_SHIPPED")
            .Select(record => Iso(record, "event_time"))
            .Where(value => value is not null)
            .OrderBy(value => value!.Raw, StringComparer.Ordinal)
            .FirstOrDefault();

    private static OrderTimeValue? Refunded(JsonElement row) =>
        Array(row, "refunds")
            .Select(refund => Iso(refund, "refund_time"))
            .Where(value => value is not null)
            .OrderBy(value => value!.Raw, StringComparer.Ordinal)
            .FirstOrDefault();

    private static string? OrderDetails(JsonElement row, JsonElement shipping)
    {
        var details = new List<OrderDetail>();
        Add(details, "订单类型", string.Join('、', Array(row, "fulfillment_order_types").Select(type => type.ValueKind == JsonValueKind.String ? type.GetString() : null).Where(type => type is not null)), "other");
        Add(details, "处理状态", Text(row, "processing_status"), "status");
        Add(details, "交易编号", Text(row, "transaction_id"), "other");
        Add(details, "买家国家", Text(shipping, "country_code") ?? Text(shipping, "country"), "buyer");
        Add(details, "最晚发货时间", Iso(Child(row, "fulfillment_requirements"), "expected_ship_time")?.Raw, "time");
        Add(details, "最晚送达时间", Iso(Child(row, "fulfillment_requirements"), "expected_delivery_time")?.Raw, "time");
        Add(details, "运单号", Array(row, "tracking_information").Select(info => Text(info, "tracking_number")).FirstOrDefault(number => number is not null), "logistics");
        Add(details, "更新时间", Iso(row, "updated_at")?.Raw, "time");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement row)
    {
        var details = new List<OrderDetail>();
        Add(details, "发货仓", Text(Child(row, "warehouse_information"), "warehouse_name"), "logistics");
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

    /// <summary>Wish 查询参数的时间格式（UTC，毫秒）。</summary>
    private static string IsoParameter(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReleasedAt(JsonElement row) =>
        Text(row, "released_at") is { } raw && TryParseTime(raw, out var value) ? value : null;

    private static bool TryParseTime(string raw, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);

    /// <summary>平台时间统一成 <c>yyyy-MM-ddTHH:mm:ssZ</c>；无法解析的文本不记录。</summary>
    private static OrderTimeValue? Iso(JsonElement element, string name) =>
        Text(element, name) is { } raw && TryParseTime(raw, out var value)
            ? new OrderTimeValue(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), TimeSource)
            : null;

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
