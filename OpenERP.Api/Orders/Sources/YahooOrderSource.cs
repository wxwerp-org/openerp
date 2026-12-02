using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.AgentJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Yahoo!ショッピング订单：<c>orderList</c> 按下单时间（日本时间，yyyyMMddHHmmss）分页取订单号，
/// 再逐单调用 <c>orderInfo</c> 取订单与商品行（<c>orderList</c> 只用来列出订单号，商品行以详情为准）。
/// 平台是 XML 接口，旺销王把响应转换成 JSON，单个子节点是对象而不是数组、层级以真实返回为准，所以解析按节点名宽松查找。
/// </summary>
public sealed class YahooOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<YahooOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Yahoo";

    private const string AgentPlatform = "yahoo";
    private const string ListApi = "/ShoppingWebService/V1/orderList";
    private const string InfoApi = "/ShoppingWebService/V1/orderInfo";
    private const string ListFields = "OrderId,OrderTime,OrderStatus";
    private const string InfoFields =
        "OrderId,OrderTime,OrderStatus,PayStatus,ShipStatus,PayMethod,ShipMethod,TotalPrice,ShipCharge," +
        "ShipFirstName,ShipLastName,ShipPrefecture,ShipRequestDate,ItemId,LineId,Title,SubCode,UnitPrice,Quantity";
    private const int PageSize = 500;
    private const int LookbackDays = 90;
    private const string TimeSource = "Yahoo";
    private const string Currency = "JPY";
    private const int MaxPages = 1000;
    private static readonly TimeSpan JapanOffset = TimeSpan.FromHours(9);

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;
        var accessToken = token.Value;

        report?.Invoke(new("pages", 0, 0, 0));
        var end = time.GetUtcNow().ToOffset(JapanOffset);
        var start = end.AddDays(-LookbackDays);
        var ids = new List<string>();
        var skipped = new Dictionary<string, int>();
        var read = 0;
        var first = 1;
        for (var page = 0; page < MaxPages; page++)
        {
            var parameters = new Dictionary<string, object>
            {
                ["Search"] = new Dictionary<string, object>
                {
                    ["Result"] = PageSize,
                    ["Start"] = first,
                    ["Sort"] = "+order_time",
                    ["Condition"] = new Dictionary<string, object>
                    {
                        ["OrderTimeFrom"] = Stamp(start),
                        ["OrderTimeTo"] = Stamp(end)
                    },
                    ["Field"] = ListFields
                }
            };
            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken, "post");
            if (response.IsErr)
                return response.Error;
            var content = Body(response.Value, "订单列表");
            if (content.Error is not null)
                return OpResults.Err(content.Error);

            var rows = Items(Find(content.Value, "OrderInfo"));
            if (rows.Count == 0 && Find(content.Value, "Result") is { ValueKind: JsonValueKind.Array } results)
                rows = Items(results);
            foreach (var row in rows)
            {
                read++;
                if (Text(row, "OrderId") is { } id)
                {
                    if (!ids.Contains(id))
                        ids.Add(id);
                    else
                        skipped["订单重复返回"] = skipped.GetValueOrDefault("订单重复返回") + 1;
                }
                else
                {
                    skipped["列表缺少订单号"] = skipped.GetValueOrDefault("列表缺少订单号") + 1;
                    logger?.LogWarning("Yahoo 订单被跳过 {Sid} 列表缺少订单号，字段 {Fields}", shop.Sid, FieldNames(row));
                }
            }

            report?.Invoke(new("pages", read, read, read));
            var total = Int(Find(content.Value, "Search"), "TotalCount") ?? Int(content.Value, "TotalCount") ?? Int(Find(content.Value, "ResultSet"), "TotalResultsAvailable");
            first += rows.Count;
            if (rows.Count == 0 || rows.Count < PageSize || (total is not null && first > total))
                break;
        }

        var orders = new List<OrderSnapshot>();
        var done = 0;
        foreach (var id in ids)
        {
            var info = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, InfoApi,
                new Dictionary<string, object> { ["Target"] = new Dictionary<string, object> { ["OrderId"] = id, ["Field"] = InfoFields } },
                accessToken, cancellationToken, "post");
            if (info.IsErr)
                return info.Error;
            var detail = Body(info.Value, "订单详情");
            if (detail.Error is not null)
                return OpResults.Err(detail.Error);

            var order = ToSnapshot(id, Find(detail.Value, "OrderInfo") is { ValueKind: JsonValueKind.Object } node ? node : detail.Value, shop, out var reason);
            if (order is null)
            {
                skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                logger?.LogWarning("Yahoo 订单被跳过 {Sid} {Reason}，字段 {Fields}", shop.Sid, reason, FieldNames(detail.Value));
            }
            else
                orders.Add(order);
            report?.Invoke(new("details", ids.Count, ++done, done));
        }

        return new OrderImportBatch(read, orders, skipped);
    }

    private sealed record Reply(JsonElement Value, string? Error);

    /// <summary>平台报错时 <c>Result.Status</c> 为 NG，错误信息在 <c>Error</c> 节点。</summary>
    private static Reply Body(JsonElement raw, string what)
    {
        if (Parse(raw) is not { ValueKind: JsonValueKind.Object } content)
            return new(default, $"Yahoo {what}响应格式不正确。");
        var error = Find(content, "Error");
        var failed = Find(content, "Status") is { ValueKind: JsonValueKind.String } status && status.GetString() == "NG";
        if (failed || error.ValueKind == JsonValueKind.Object)
        {
            var message = Text(error, "Message") ?? Text(error, "Code") ?? Scalar(error);
            return new(content, $"Yahoo {what}查询失败：{message ?? "未知错误"}");
        }

        return new(content, null);
    }

    private static OrderSnapshot? ToSnapshot(string orderId, JsonElement info, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var lines = new List<OrderLineSnapshot>();
        foreach (var item in Items(Find(info, "Item")))
        {
            var quantity = Int(item, "Quantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            lines.Add(new(null, null, Text(item, "LineId"), Text(item, "SubCode") ?? Text(item, "ItemId"), quantity.Value, null, null,
                Text(item, "Title"), null, null, Money(item, "UnitPrice"), Currency, null, null));
        }

        if (lines.Count == 0)
        {
            skipReason = "详情缺少商品行";
            return null;
        }

        var status = Scalar(Find(info, "OrderStatus")) ?? "未知";
        var shipLast = Scalar(Find(info, "ShipLastName"));
        var shipFirst = Scalar(Find(info, "ShipFirstName"));
        var buyer = string.Join(' ', new[] { shipLast, shipFirst }.Where(name => name is not null));
        decimal? total = Price(Find(info, "TotalPrice"))
            ?? (lines.All(line => line.UnitPrice is not null) ? lines.Sum(line => line.UnitPrice!.Value * line.Quantity) : null);
        var shipMethod = Scalar(Find(info, "ShipMethod"));
        var details = new List<OrderDetail>();
        Add(details, "支付状态", Scalar(Find(info, "PayStatus")), "status");
        Add(details, "发货状态", Scalar(Find(info, "ShipStatus")), "status");
        Add(details, "支付方式", Scalar(Find(info, "PayMethod")), "other");
        Add(details, "配送方式", shipMethod, "logistics");
        Add(details, "运费", Scalar(Find(info, "ShipCharge")), "other");
        Add(details, "收货都道府县", Scalar(Find(info, "ShipPrefecture")), "buyer");
        Add(details, "指定送达日", Scalar(Find(info, "ShipRequestDate")), "time");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(TimeValue(Scalar(Find(info, "OrderTime")), TimeSource), null, null, null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, status, null)], lines,
            Buyer: buyer.Length == 0 ? null : buyer, TotalAmount: total, TotalCurrency: Currency, Logistics: shipMethod,
            Details: Serialize(details));
    }

    private static decimal? Price(JsonElement value) =>
        Scalar(value) is { } text && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string Stamp(DateTimeOffset value) => value.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
}
