using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.PlatformJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Shopee 店铺订单：只传店铺 Sid，授权由旺销王托管。
/// 订单列表 <c>/order/get_order_list</c> 只返回订单号和状态，且一次查询的时间跨度最多 15 天，
/// 因此按 15 天分段用游标翻页取订单号，再用 <c>/order/get_order_detail</c>（每次最多 50 个）读取商品行与金额。
/// 参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/shopee</c>），以真实返回为准。
/// </summary>
public sealed class ShopeeOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<ShopeeOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Shopee";

    private const string AgentPlatform = "shopee";
    private const string ListApi = "/order/get_order_list";
    private const string DetailApi = "/order/get_order_detail";
    private const int PageSize = 100;
    private const int DetailBatchSize = 50;
    private const int LookbackDays = 90;
    private const int WindowDays = 15;
    private const int MaxPagesPerWindow = 1000;
    private const string TimeSource = "Shopee";
    private const string AuthorizationExpired = "该店铺的平台授权已失效，请在旺销王重新授权后重试。";

    // 详情默认只返回订单号、状态、时间等基础字段，商品行、金额、收件人等必须显式要求。
    private const string DetailFields =
        "buyer_user_id,buyer_username,estimated_shipping_fee,recipient_address,actual_shipping_fee,note,item_list,pay_time," +
        "buyer_cancel_reason,cancel_by,cancel_reason,fulfillment_flag,pickup_done_time,package_list,shipping_carrier," +
        "payment_method,total_amount";

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;

        var accessToken = token.Value;
        report?.Invoke(new("pages", 0, 0, 0));
        var end = time.GetUtcNow().ToUnixTimeSeconds();
        var start = end - LookbackDays * 86400L;

        // 1) 分段列出订单号（窗口之间不重叠，仍按订单号去重以防平台边界取整）。
        var orderSns = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var from = start; from < end; from += WindowDays * 86400L)
        {
            var to = Math.Min(from + WindowDays * 86400L - 1, end);
            string? cursor = null;
            for (var page = 0; page < MaxPagesPerWindow; page++)
            {
                var parameters = new Dictionary<string, string>
                {
                    ["time_range_field"] = "create_time",
                    ["time_from"] = from.ToString(CultureInfo.InvariantCulture),
                    ["time_to"] = to.ToString(CultureInfo.InvariantCulture),
                    ["page_size"] = PageSize.ToString(CultureInfo.InvariantCulture)
                };
                if (cursor is not null)
                    parameters["cursor"] = cursor;
                var response = await agent.InvokeAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken, "GET");
                var content = Content(response, "订单列表");
                if (content.IsErr)
                    return content.Error;

                var data = Child(content.Value, "response");
                foreach (var row in Array(data, "order_list"))
                    if (Text(row, "order_sn") is { } sn && seen.Add(sn))
                        orderSns.Add(sn);

                report?.Invoke(new("pages", orderSns.Count, orderSns.Count, orderSns.Count));
                cursor = Text(data, "next_cursor");
                if (Child(data, "more").ValueKind != JsonValueKind.True || cursor is null)
                    break;
            }
        }

        // 2) 分批读取详情并转换。
        var skipped = new Dictionary<string, int>();
        var orders = new List<OrderSnapshot>();
        var processed = 0;
        foreach (var batch in orderSns.Chunk(DetailBatchSize))
        {
            var parameters = new Dictionary<string, string>
            {
                ["order_sn_list"] = string.Join(',', batch),
                ["response_optional_fields"] = DetailFields
            };
            var response = await agent.InvokeAsync(AgentPlatform, shop.Sid, DetailApi, parameters, accessToken, cancellationToken, "GET");
            var content = Content(response, "订单详情");
            if (content.IsErr)
                return content.Error;

            var details = Array(Child(content.Value, "response"), "order_list")
                .Where(row => Text(row, "order_sn") is not null)
                .GroupBy(row => Text(row, "order_sn")!)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var sn in batch)
            {
                string? reason = null;
                var order = details.TryGetValue(sn, out var row) ? ToSnapshot(row, shop, out reason) : null;
                if (order is null)
                {
                    reason ??= "详情缺少该订单";
                    skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
                    logger?.LogWarning("Shopee 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason,
                        details.TryGetValue(sn, out var found) ? FieldNames(found) : "无");
                }
                else
                    orders.Add(order);
            }

            processed += batch.Length;
            report?.Invoke(new("details", orderSns.Count, orderSns.Count, processed));
        }

        return new OrderImportBatch(orderSns.Count, orders, skipped);
    }

    /// <summary>取出平台响应；平台报错（<c>error</c> 非空）整体失败，授权失效给出明确提示。</summary>
    private static OpResult<JsonElement> Content(OpResult<JsonElement> response, string what)
    {
        if (response.IsErr)
            return response.Error;
        var content = Unwrap(response.Value, $"Shopee {what}响应格式不正确。");
        if (content.IsErr)
            return content;

        var error = Text(content.Value, "error");
        if (error is null)
            return content;
        var message = Text(content.Value, "message");
        if (error == "error_auth" || message?.Contains("access_token", StringComparison.OrdinalIgnoreCase) == true)
            return OpResults.Err(AuthorizationExpired);
        return OpResults.Err($"Shopee {what}查询失败：{message ?? error}");
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var orderId = Text(row, "order_sn")!;
        var currency = Text(row, "currency");
        var lines = new List<OrderLineSnapshot>();
        foreach (var item in Array(row, "item_list"))
        {
            var quantity = Number(item, "model_quantity_purchased");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            lines.Add(new(Text(item, "item_id"), Text(item, "order_item_id"), Text(item, "model_id"),
                Text(item, "model_sku") ?? Text(item, "item_sku"), quantity.Value, null, null, Text(item, "item_name"),
                Text(Child(item, "image_info"), "image_url"), Text(item, "model_name"),
                Decimal(item, "model_discounted_price") ?? Decimal(item, "model_original_price"), currency,
                Text(row, "shipping_carrier"), LineDetails(item)));
        }

        if (lines.Count == 0)
        {
            skipReason = "详情缺少商品行";
            return null;
        }

        var status = Text(row, "order_status") ?? "未知";
        var address = Child(row, "recipient_address");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(Seconds(row, "create_time", TimeSource), Seconds(row, "pay_time", TimeSource),
                Seconds(row, "pickup_done_time", TimeSource), null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, status, null)], lines,
            Buyer: Text(row, "buyer_username") ?? Text(address, "name"),
            TotalAmount: Decimal(row, "total_amount"), TotalCurrency: currency,
            Logistics: Text(row, "shipping_carrier") ?? Text(row, "checkout_shipping_carrier"),
            Details: OrderDetails(row));
    }

    private static string? OrderDetails(JsonElement row)
    {
        var details = new List<OrderDetail>();
        Add(details, "站点", Text(row, "region"), "buyer");
        Add(details, "收货人", Text(Child(row, "recipient_address"), "name"), "buyer");
        Add(details, "买家留言", Text(row, "message_to_seller"), "buyer");
        Add(details, "支付方式", Text(row, "payment_method"), "payment");
        if (Child(row, "cod").ValueKind == JsonValueKind.True)
            Add(details, "货到付款", "是", "payment");
        Add(details, "预估运费", Text(row, "estimated_shipping_fee"), "payment");
        Add(details, "实际运费", Text(row, "actual_shipping_fee"), "payment");
        Add(details, "履约方式", Text(row, "fulfillment_flag"), "logistics");
        Add(details, "包裹号", string.Join(',', Array(row, "package_list").Select(package => Text(package, "package_number")).OfType<string>()), "logistics");
        Add(details, "最晚发货时间", SecondsText(row, "ship_by_date"), "time");
        Add(details, "更新时间", SecondsText(row, "update_time"), "time");
        Add(details, "取消方", Text(row, "cancel_by"), "status");
        Add(details, "取消原因", Text(row, "cancel_reason") ?? Text(row, "buyer_cancel_reason"), "status");
        Add(details, "卖家备注", Text(row, "note"), "other");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "商品原价", Text(item, "model_original_price"), "price");
        Add(details, "促销类型", Text(item, "promotion_type"), "other");
        Add(details, "发货仓", Text(item, "product_location_id"), "logistics");
        return Serialize(details);
    }
}
