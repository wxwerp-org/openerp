using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.PlatformJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 AeRu（AliExpress 俄罗斯本土）订单：只传店铺 Sid，授权由旺销王托管。
/// 订单列表 <c>/seller-api/v1/order/get-order-list</c> 已包含商品行（<c>order_lines</c>）和金额，不再逐单读取详情；
/// 用 <c>page</c>（从 1 开始）和 <c>page_size</c> 翻页，<c>date_start</c>/<c>date_end</c> 取最近 90 天创建的订单。
/// 金额字段单位是「分」，换算成元。参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/aeru/get-order-list</c>），以真实返回为准。
/// </summary>
public sealed class AeRuOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<AeRuOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "AeRu";

    private const string AgentPlatform = "aeru";
    private const string ListApi = "/seller-api/v1/order/get-order-list";
    private const int PageSize = 50;
    private const int LookbackDays = 90;
    private const int MaxPages = 2000;
    private const string TimeSource = "AeRu";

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
        var total = 0;
        var read = 0;
        var fetched = 0;
        for (var page = 1; page <= MaxPages; page++)
        {
            var parameters = new Dictionary<string, object>
            {
                ["page"] = page,
                ["page_size"] = PageSize,
                ["date_start"] = Iso(start),
                ["date_end"] = Iso(end),
                ["sorting_field"] = "OrderCreatedAt",
                ["sorting_order"] = "Desc"
            };
            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken,
                cancellationToken, "post");
            if (response.IsErr)
                return response.Error;

            var content = Unwrap(response.Value, "AeRu 订单列表响应格式不正确。");
            if (content.IsErr)
                return content.Error;
            if (Error(content.Value) is { } error)
                return OpResults.Err(PlatformFailure.Message("AeRu", "订单列表", error));
            var data = Child(content.Value, "data");
            if (data.ValueKind != JsonValueKind.Object)
                return OpResults.Err("AeRu 订单列表响应缺少 data。");

            total = Number(data, "total_count") ?? total;
            var rows = Array(data, "orders");
            fetched += rows.Count;
            foreach (var row in rows)
            {
                var id = Text(row, "id");
                if (id is not null && !seen.Add(id))
                    continue;
                read++;
                var order = ToSnapshot(row, shop, out var reason);
                if (order is null)
                {
                    skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                    logger?.LogWarning("AeRu 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(row));
                }
                else
                    orders.Add(order);
            }

            report?.Invoke(new("pages", Math.Max(total, read), read, read));
            var hasTotal = Child(data, "total_count").ValueKind != JsonValueKind.Undefined;
            if (rows.Count == 0 || (hasTotal ? fetched >= total : rows.Count < PageSize))
                break;
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    /// <summary>响应的 <c>error</c> 字段非空表示失败：可能是文本，也可能是带 message 的对象。</summary>
    private static string? Error(JsonElement content)
    {
        var error = Child(content, "error");
        return error.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(error.GetString()) ? null : error.GetString(),
            JsonValueKind.Object => Text(error, "message") ?? Text(error, "code") ?? error.GetRawText(),
            JsonValueKind.Undefined or JsonValueKind.Null => null,
            _ => error.GetRawText()
        };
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

        var lines = new List<OrderLineSnapshot>();
        foreach (var line in Array(row, "order_lines"))
        {
            var quantity = Number(line, "quantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            var specs = Child(line, "properties") is { ValueKind: JsonValueKind.Array } properties
                ? string.Join(" / ", properties.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()))
                : null;
            lines.Add(new(Text(line, "item_id"), null, Text(line, "sku_id"), Text(line, "sku_code"), quantity.Value, null, null,
                Text(line, "name"), Text(line, "img_url"), string.IsNullOrEmpty(specs) ? null : specs,
                Money(line, "item_price"), Text(line, "currency"), null, LineDetails(line)));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var status = Text(row, "status") ?? "未知";
        var info = Child(row, "delivery_info");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(PlatformTime.Value(Text(row, "created_at"), TimeSource), PlatformTime.Value(Text(row, "paid_at"), TimeSource), null, null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, status, Text(row, "delivery_status"))], lines,
            Buyer: Text(Child(info, "receiver"), "name"), TotalAmount: Money(row, "total_amount"),
            TotalCurrency: lines.Select(line => line.Currency).FirstOrDefault(code => code is not null),
            Details: OrderDetails(row, info));
    }

    private static string? OrderDetails(JsonElement row, JsonElement info)
    {
        var details = new List<OrderDetail>();
        Add(details, "支付状态", Text(row, "payment_status"), "payment");
        Add(details, "配送状态", Text(row, "delivery_status"), "logistics");
        Add(details, "卖家后台显示状态", Text(row, "order_display_status"), "status");
        Add(details, "风控状态", Text(row, "antifraud_status"), "status");
        Add(details, "完成原因", Text(row, "finish_reason"), "status");
        Add(details, "买家国家", Text(info, "country"), "buyer");
        Add(details, "建议发货日期", Text(row, "cut_off_date"), "time");
        Add(details, "最晚发货日期", Text(row, "shipping_deadline"), "time");
        Add(details, "更新时间", Text(row, "updated_at"), "time");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement line)
    {
        var details = new List<OrderDetail>();
        Add(details, "商品行号", Text(line, "id"), "other");
        Add(details, "纠纷状态", Text(line, "issue_status"), "status");
        return Serialize(details);
    }

    /// <summary>平台金额单位是「分」，换算成元。</summary>
    private static decimal? Money(JsonElement element, string name) => Decimal(element, name) / 100m;

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
