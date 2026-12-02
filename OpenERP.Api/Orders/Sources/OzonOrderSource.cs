using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Ozon FBS 货件（posting）：只传店铺 Sid，Client-Id / Api-Key 由旺销王托管。
/// 货件列表 <c>/v4/posting/fbs/list</c> 已包含商品行，不再逐单读取详情；Ozon 以货件为发货单位，
/// 订单号使用货件号（<c>posting_number</c>，如 93489047-0108-1）。参数、字段以真实返回为准。
/// </summary>
public sealed class OzonOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<OzonOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Ozon";

    private const string AgentPlatform = "ozon";
    private const string ListApi = "/v4/posting/fbs/list";
    private const int PageSize = 100;
    private const int LookbackDays = 90;
    private const string TimeSource = "Ozon";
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
        var read = 0;
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var parameters = new Dictionary<string, object>
            {
                ["limit"] = PageSize,
                ["sort_dir"] = "DESC",
                ["filter"] = new Dictionary<string, object>
                {
                    ["since"] = Iso(start),
                    ["to"] = Iso(end)
                }
            };
            if (cursor is not null)
                parameters["cursor"] = cursor;

            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken);
            if (response.IsErr)
                return response.Error;

            var content = response.Value;
            if (content.ValueKind != JsonValueKind.Object)
                return OpResults.Err("Ozon 货件列表响应格式不正确。");
            if (!content.TryGetProperty("postings", out var postings) && content.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.Object)
                content = result;
            if (Text(content, "message") is { } error && !content.TryGetProperty("postings", out _))
                return OpResults.Err($"Ozon 货件列表查询失败：{error}");

            var rows = Array(content, "postings");
            foreach (var row in rows)
            {
                read++;
                var order = ToSnapshot(row, shop, out var reason);
                if (order is null)
                {
                    skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                    logger?.LogWarning("Ozon 货件被跳过 {Sid} {Reason}，字段 {Fields}", shop.Sid, reason, FieldNames(row));
                }
                else
                    orders.Add(order);
            }

            report?.Invoke(new("pages", read, read, read));
            cursor = Text(content, "cursor");
            if (rows.Count == 0 || cursor is null || Bool(content, "has_next") != true)
                break;
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var postingNumber = Text(row, "posting_number");
        if (postingNumber is null)
        {
            skipReason = "列表缺少货件号";
            return null;
        }

        var lines = new List<OrderLineSnapshot>();
        foreach (var product in Array(row, "products"))
        {
            var quantity = Number(product, "quantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            var price = product.TryGetProperty("price", out var priceElement) ? priceElement : default;
            lines.Add(new(null, null, Text(product, "sku"), Text(product, "offer_id"), quantity.Value, null, null,
                Text(product, "name"), null, Text(product, "product_color"), Decimal(price, "amount"), Text(price, "currency"),
                null, null));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        decimal? total = lines.All(line => line.UnitPrice is not null) ? lines.Sum(line => line.UnitPrice!.Value * line.Quantity) : null;
        var currency = lines.Select(line => line.Currency).FirstOrDefault(code => code is not null);
        row.TryGetProperty("delivery_method", out var delivery);
        row.TryGetProperty("customer", out var customer);
        var status = Text(row, "status") ?? "未知";
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{postingNumber}", postingNumber, shop.Sid, PlatformName, status,
            new OrderTimes(TimeValue(Text(row, "in_process_at")), null, TimeValue(Text(row, "delivering_date")), null),
            [new PlatformOrderSnapshot(postingNumber, shop.Sid, status, Text(row, "substatus"))], lines,
            Buyer: Text(customer, "name"), TotalAmount: total, TotalCurrency: currency,
            Logistics: Text(delivery, "name"), Details: Details(row, delivery, customer));
    }

    private static string? Details(JsonElement row, JsonElement delivery, JsonElement customer)
    {
        var details = new List<OrderDetail>();
        Add(details, "订单号", Text(row, "order_number"), "other");
        Add(details, "子状态", Text(row, "substatus"), "status");
        Add(details, "履约模式", Text(row, "delivery_schema"), "logistics");
        Add(details, "运单号", Text(row, "tracking_number"), "logistics");
        Add(details, "发货仓", Text(delivery, "warehouse"), "logistics");
        Add(details, "承运商", Text(delivery, "tpl_provider"), "logistics");
        Add(details, "最晚发货时间", Text(row, "shipment_date"), "time");
        Add(details, "买家国家", customer.ValueKind == JsonValueKind.Object && customer.TryGetProperty("address", out var address) ? Text(address, "country") : null, "buyer");
        if (row.TryGetProperty("cancellation", out var cancellation))
            Add(details, "取消原因", Text(cancellation, "cancel_reason"), "status");
        return details.Count == 0
            ? null
            : JsonSerializer.Serialize(details, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static void Add(List<OrderDetail> details, string label, string? value, string group)
    {
        if (!string.IsNullOrWhiteSpace(value))
            details.Add(new(label, value.Trim(), group));
    }

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static OrderTimeValue? TimeValue(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : new OrderTimeValue(raw.Trim(), TimeSource);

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
