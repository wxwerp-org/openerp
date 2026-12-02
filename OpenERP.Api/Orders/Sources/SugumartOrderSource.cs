using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.PlatformJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Sugumart（露天跨境）订单：只传店铺 Sid，授权由旺销王托管。
/// 订单列表 <c>GET /openapi/v1/orders</c> 只有订单摘要（没有商品行），用 <c>limit</c>/<c>offset</c> 翻页并以
/// <c>created_from</c>/<c>created_to</c> 取最近 90 天；再逐单调用 <c>GET /openapi/v1/orders/{order_id}</c> 读取商品行、
/// 收件和履约信息。旺销王的 Sugumart 代理把 HTTP 方法写在 <c>api</c> 里（如 <c>GET /openapi/v1/orders</c>），路径参数放在 <c>params</c>。
/// 参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/sugumart</c>），以真实返回为准。
/// </summary>
public sealed class SugumartOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<SugumartOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Sugumart";

    private const string AgentPlatform = "sugumart";
    private const string ListApi = "GET /openapi/v1/orders";
    private const string DetailApi = "GET /openapi/v1/orders/{order_id}";
    private const int PageSize = 100;
    private const int LookbackDays = 90;
    private const int MaxPages = 2000;
    private const string TimeSource = "Sugumart";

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

        // 1) 分页列出订单摘要。
        var summaries = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        var fetched = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var parameters = new Dictionary<string, object>
            {
                ["limit"] = PageSize,
                ["offset"] = page * PageSize,
                ["created_from"] = Iso(start),
                ["created_to"] = Iso(end)
            };
            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken);
            if (response.IsErr)
                return response.Error;

            var data = Data(response.Value, "订单列表");
            if (data.IsErr)
                return data.Error;

            total = Number(data.Value, "count") ?? total;
            var rows = Array(data.Value, "orders");
            fetched += rows.Count;
            foreach (var row in rows)
            {
                if (Text(row, "id") is { } id && !seen.Add(id))
                    continue;
                summaries.Add(row);
            }

            report?.Invoke(new("pages", Math.Max(total, summaries.Count), summaries.Count, 0));
            var hasTotal = Child(data.Value, "count").ValueKind != JsonValueKind.Undefined;
            if (rows.Count == 0 || (hasTotal ? fetched >= total : rows.Count < PageSize))
                break;
        }

        // 2) 逐单读取详情（商品行只在详情里）。
        var skipped = new Dictionary<string, int>();
        var orders = new List<OrderSnapshot>();
        var read = 0;
        foreach (var summary in summaries)
        {
            read++;
            var id = Text(summary, "id");
            if (id is null || Text(summary, "ruten_order_id") is null)
            {
                Skip(skipped, shop, "列表缺少订单号", summary);
                continue;
            }

            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, DetailApi,
                new Dictionary<string, object> { ["order_id"] = id }, accessToken, cancellationToken);
            if (response.IsErr)
                return response.Error;
            var data = Data(response.Value, "订单详情");
            if (data.IsErr)
                return data.Error;

            var detail = Child(data.Value, "order");
            string? reason = "详情缺少订单";
            var order = detail.ValueKind == JsonValueKind.Object ? ToSnapshot(summary, detail, shop, out reason) : null;
            if (order is null)
                Skip(skipped, shop, reason!, summary);
            else
                orders.Add(order);
            report?.Invoke(new("details", summaries.Count, read, read));
        }

        report?.Invoke(new("details", summaries.Count, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    private void Skip(Dictionary<string, int> skipped, PlatformShopRef shop, string reason, JsonElement row)
    {
        skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
        logger?.LogWarning("Sugumart 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(row));
    }

    /// <summary>取出业务数据：<c>content.success</c> 为 false 或带 error 时失败；<c>content.data</c> 必须是对象。</summary>
    private static OpResult<JsonElement> Data(JsonElement raw, string what)
    {
        var content = Unwrap(raw, $"Sugumart {what}响应格式不正确。");
        if (content.IsErr)
            return content.Error;
        var body = content.Value;
        var error = Child(body, "error");
        if (Child(body, "success").ValueKind == JsonValueKind.False || error.ValueKind is JsonValueKind.Object or JsonValueKind.String)
        {
            var message = error.ValueKind == JsonValueKind.Object
                ? Text(error, "message") ?? Text(error, "code")
                : error.ValueKind == JsonValueKind.String ? error.GetString() : null;
            return OpResults.Err(PlatformFailure.Message("Sugumart", what, message ?? Text(body, "message")));
        }

        var data = Child(body, "data");
        return data.ValueKind == JsonValueKind.Object ? data : OpResults.Err($"Sugumart {what}响应缺少 data。");
    }

    private static OrderSnapshot? ToSnapshot(JsonElement summary, JsonElement detail, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var orderNumber = Text(detail, "ruten_order_id") ?? Text(summary, "ruten_order_id")!;
        var lines = new List<OrderLineSnapshot>();
        foreach (var item in Array(detail, "items"))
        {
            var quantity = Number(item, "quantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            lines.Add(new(Text(item, "product_id") ?? Text(item, "ruten_item_id"), null, Text(item, "sku_id"), Text(item, "sku"),
                quantity.Value, null, null, Text(item, "item_name"), Text(item, "image_url"), Text(item, "spec_name"),
                Decimal(item, "unit_price"), Text(item, "currency"), null, LineDetails(item)));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var status = Text(detail, "status") ?? Text(summary, "status") ?? "未知";
        var fulfillment = Child(detail, "fulfillment");
        var address = Child(detail, "shipping_address");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderNumber}", orderNumber, shop.Sid, PlatformName, status,
            new OrderTimes(
                PlatformTime.Value(Text(detail, "created_at") ?? Text(summary, "created_at"), TimeSource),
                PlatformTime.Value(Text(detail, "paid_at"), TimeSource),
                PlatformTime.Value(Text(fulfillment, "shipped_at"), TimeSource), null),
            [new PlatformOrderSnapshot(orderNumber, shop.Sid, status, Text(detail, "view_status") ?? Text(summary, "view_status"))], lines,
            Buyer: Text(address, "name") ?? Text(detail, "recipient_name") ?? Text(detail, "buyer_name"),
            TotalAmount: Decimal(detail, "total_amount") ?? Decimal(summary, "total_amount"),
            TotalCurrency: Text(detail, "currency") ?? Text(summary, "currency"),
            Logistics: Text(fulfillment, "carrier_code"), Details: OrderDetails(detail, fulfillment, address));
    }

    private static string? OrderDetails(JsonElement detail, JsonElement fulfillment, JsonElement address)
    {
        var details = new List<OrderDetail>();
        Add(details, "商品金额", Text(detail, "product_amount"), "payment");
        Add(details, "露天物流费", Text(detail, "shipping_amount"), "payment");
        Add(details, "平台扣点", Text(detail, "ruten_fee"), "payment");
        Add(details, "跨境运费", Text(detail, "shipping_fee"), "payment");
        Add(details, "税费", Text(detail, "tax_amount"), "payment");
        Add(details, "结算金额", Text(detail, "settlement"), "payment");
        Add(details, "露天订单状态", Text(detail, "ruten_order_status"), "status");
        Add(details, "露天付款状态", Text(detail, "ruten_pay_status"), "status");
        Add(details, "露天出货状态", Text(detail, "ruten_shipping_status"), "status");
        Add(details, "取消状态", Text(Child(detail, "cancellation"), "status"), "status");
        Add(details, "取消原因", Text(Child(detail, "cancellation"), "reason"), "status");
        Add(details, "运单号", Text(fulfillment, "tracking_number"), "logistics");
        Add(details, "集货单号", Text(fulfillment, "fulfillment_no"), "logistics");
        Add(details, "运输方式", Text(fulfillment, "transport_mode"), "logistics");
        Add(details, "集运仓", Text(fulfillment, "warehouse_code"), "logistics");
        Add(details, "履约状态", Text(fulfillment, "status"), "logistics");
        Add(details, "买家国家/地区", Text(address, "country_code"), "buyer");
        Add(details, "取消完成时间", Text(detail, "cancelled_at"), "time");
        Add(details, "订单完成时间", Text(detail, "completed_at"), "time");
        Add(details, "更新时间", Text(detail, "updated_at"), "time");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "露天商品 ID", Text(item, "ruten_item_id"), "other");
        Add(details, "商品小计", Text(item, "product_amount"), "payment");
        return Serialize(details);
    }

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
