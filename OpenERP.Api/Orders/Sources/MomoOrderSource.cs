using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.PlatformJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Momo（富邦 momo 购物网，本土店铺）订单：只传店铺 Sid，授权由旺销王托管。
/// 订单查询 <c>/VendorApi/OrderQuery</c> 的日期区间最长 30 天，因此按 30 天分段、用 <c>pageIndex</c> 翻页；
/// 返回的 <c>listOrder</c> 已含品项 <c>listItem</c>，不再逐单读取详情。日期按台北时间（UTC+8）计算。
/// 参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/momo/orderquery</c>），以真实返回为准。
/// </summary>
public sealed class MomoOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<MomoOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Momo";

    private const string AgentPlatform = "momo";
    private const string ListApi = "/VendorApi/OrderQuery";
    private const int PageSize = 100;
    private const int LookbackDays = 89;
    private const int WindowDays = 30;
    private const int MaxPagesPerWindow = 1000;
    private const string TimeSource = "Momo";
    private const string Currency = "TWD";

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;

        var accessToken = token.Value;
        report?.Invoke(new("pages", 0, 0, 0));
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime.AddHours(8));
        var start = today.AddDays(-LookbackDays);

        var skipped = new Dictionary<string, int>();
        var orders = new List<OrderSnapshot>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var read = 0;
        var finishedTotal = 0;
        for (var from = start; from <= today; from = from.AddDays(WindowDays))
        {
            var to = from.AddDays(WindowDays - 1) > today ? today : from.AddDays(WindowDays - 1);
            var windowRead = 0;
            for (var page = 1; page <= MaxPagesPerWindow; page++)
            {
                var parameters = new Dictionary<string, object>
                {
                    ["pageIndex"] = page,
                    ["maxPerPage"] = PageSize,
                    ["queryDateType"] = "OrderDate",
                    ["fromDate"] = from.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture),
                    ["toDate"] = to.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture),
                    ["deliveryType"] = "All",
                    ["storeDeliveryType"] = "All",
                    ["orderStatus"] = "All"
                };
                var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken,
                    cancellationToken, "post");
                if (response.IsErr)
                    return response.Error;

                var content = Unwrap(response.Value, "Momo 订单列表响应格式不正确。");
                if (content.IsErr)
                    return content.Error;
                if (Text(content.Value, "errorMessage") is { } error)
                    return OpResults.Err(PlatformFailure.Message("Momo", "订单列表", error));
                var windowTotal = Number(content.Value, "totalOrders");
                if (Child(content.Value, "listOrder").ValueKind != JsonValueKind.Array && windowTotal is null)
                    return OpResults.Err("Momo 订单列表响应缺少 listOrder。");

                var rows = Array(content.Value, "listOrder");
                foreach (var row in rows)
                {
                    var orderNo = Text(row, "orderNo");
                    if (orderNo is not null && !seen.Add(orderNo))
                        continue;
                    read++;
                    var order = ToSnapshot(row, shop, out var reason);
                    if (order is null)
                    {
                        skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                        logger?.LogWarning("Momo 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(row));
                    }
                    else
                        orders.Add(order);
                }

                windowRead += rows.Count;
                report?.Invoke(new("pages", Math.Max(finishedTotal + (windowTotal ?? 0), read), read, read));
                if (rows.Count == 0 || (windowTotal is { } total ? windowRead >= total : rows.Count < PageSize))
                    break;
            }

            finishedTotal += windowRead;
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var orderNo = Text(row, "orderNo");
        if (orderNo is null)
        {
            skipReason = "列表缺少订单号";
            return null;
        }

        var items = Array(row, "listItem");
        if (items.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var lines = new List<OrderLineSnapshot>();
        foreach (var item in items)
        {
            var quantity = Number(item, "quantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            var specs = string.Join(" / ", new[] { Text(item, "goodsInfo1"), Text(item, "goodsInfo2") }.Where(text => text is not null));
            lines.Add(new(Text(item, "goodsNo"), null, Text(item, "goodsdtCode"), Text(item, "entpGoodsNo"), quantity.Value, null, null,
                Text(item, "goodsName"), null, specs.Length == 0 ? null : specs, null, Currency,
                Text(item, "deliveryCompany"), LineDetails(item)));
        }

        var first = items[0];
        var amounts = items.Select(item => Decimal(item, "orderAmount")).ToList();
        decimal? total = amounts.All(amount => amount is not null) ? amounts.Sum(amount => amount!.Value) : null;
        var statuses = items.Select(item => Text(item, "itemStatus")).OfType<string>().Distinct().ToList();
        var status = statuses.Count == 0 ? "未知" : string.Join(" / ", statuses);
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderNo}", orderNo, shop.Sid, PlatformName, status,
            // 订单查询没有下单时间字段，只有预计出货、出货和转单时间。
            new OrderTimes(null, null, items.Select(item => PlatformTime.Value(Text(item, "shipDate"), TimeSource)).FirstOrDefault(value => value is not null), null),
            [new PlatformOrderSnapshot(orderNo, shop.Sid, statuses.FirstOrDefault(), Text(first, "shipStatus"))], lines,
            Buyer: Text(first, "receiverName") ?? Text(first, "customerName"), TotalAmount: total,
            TotalCurrency: total is null ? null : Currency,
            Logistics: Text(first, "deliveryCompany") ?? Text(first, "customerDeliveryType"), Details: OrderDetails(first));
    }

    private static string? OrderDetails(JsonElement first)
    {
        var details = new List<OrderDetail>();
        Add(details, "配送类型", Text(first, "deliveryType"), "logistics");
        Add(details, "买家选择的配送方式", Text(first, "customerDeliveryType"), "logistics");
        Add(details, "配送单号", Text(first, "deliveryNo"), "logistics");
        Add(details, "出货地", Text(first, "outplaceAddr"), "logistics");
        Add(details, "预计出货日", Text(first, "planShipDate"), "time");
        Add(details, "订购人", Text(first, "customerName"), "buyer");
        Add(details, "客户配送需求", Text(first, "customerDeliveryMessage"), "buyer");
        Add(details, "发票号码", Text(first, "invoiceNo"), "payment");
        Add(details, "当前状态转单时间", Text(first, "lastProcDate"), "time");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "品项流水号", Text(item, "orderSeq"), "other");
        Add(details, "品项状态", Text(item, "itemStatus"), "status");
        Add(details, "商品货态", Text(item, "shipStatus"), "status");
        Add(details, "品项金额", Text(item, "orderAmount"), "payment");
        Add(details, "配送单号", Text(item, "deliveryNo"), "logistics");
        return Serialize(details);
    }
}
