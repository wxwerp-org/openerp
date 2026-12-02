using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.AgentJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Yandex Market 订单：一个旺销王店铺对应卖家账号下的全部店铺（campaign），
/// 先用 <c>getCampaigns</c> 取 campaignId，再对每个 campaign 按 30 天窗口分页读取 <c>getOrders</c>（日期格式 dd-MM-yyyy，
/// 与旺销王自己的订单同步一致）。订单列表已包含商品行，不再逐单读取详情。
/// </summary>
public sealed class YandexOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<YandexOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Yandex";

    private const string AgentPlatform = "yandex";
    private const string CampaignsApi = "getCampaigns";
    private const string OrdersApi = "getOrders";
    private const int PageSize = 50;
    private const int WindowDays = 30;
    private const int Windows = 3;
    private const string TimeSource = "Yandex";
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
        var campaigns = await ReadCampaignsAsync(shop, accessToken, cancellationToken);
        if (campaigns.IsErr)
            return campaigns.Error;

        var today = time.GetUtcNow().UtcDateTime.Date;
        var skipped = new Dictionary<string, int>();
        var orders = new Dictionary<string, OrderSnapshot>();
        var read = 0;
        foreach (var campaignId in campaigns.Value)
        {
            for (var window = 0; window < Windows; window++)
            {
                var to = today.AddDays(-window * WindowDays);
                var from = to.AddDays(-(WindowDays - 1));
                for (var page = 1; page <= MaxPages; page++)
                {
                    var parameters = new Dictionary<string, object>
                    {
                        ["path"] = new Dictionary<string, object> { ["campaignId"] = campaignId },
                        ["query"] = new Dictionary<string, object>
                        {
                            ["fromDate"] = Date(from),
                            ["toDate"] = Date(to),
                            ["page"] = page,
                            ["pageSize"] = PageSize
                        }
                    };
                    var response = await agent.InvokeJsonAsync(
                        AgentPlatform, shop.Sid, OrdersApi, parameters, accessToken, cancellationToken);
                    if (response.IsErr)
                        return response.Error;
                    var content = Body(response.Value, "订单列表");
                    if (content.Error is not null)
                        return OpResults.Err(content.Error);

                    var rows = Elements(content.Value, "orders");
                    foreach (var row in rows)
                    {
                        read++;
                        var order = ToSnapshot(row, shop, campaignId, out var reason);
                        if (order is null)
                        {
                            skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                            logger?.LogWarning("Yandex 订单被跳过 {Sid} {Reason}，字段 {Fields}", shop.Sid, reason, FieldNames(row));
                        }
                        else if (!orders.TryAdd(order.ErpId, order))
                            skipped["订单重复返回"] = skipped.GetValueOrDefault("订单重复返回") + 1;
                    }

                    report?.Invoke(new("pages", read, read, read));
                    var pages = Int(Child(content.Value, "pager"), "pagesCount");
                    if (rows.Count == 0 || (pages is not null ? page >= pages : rows.Count < PageSize))
                        break;
                }
            }
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, [.. orders.Values], skipped);
    }

    private async Task<OpResult<List<string>>> ReadCampaignsAsync(
        PlatformShopRef shop, ErpAccessToken accessToken, CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var parameters = new Dictionary<string, object>
            {
                ["query"] = new Dictionary<string, object> { ["page"] = page, ["pageSize"] = PageSize }
            };
            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, CampaignsApi, parameters, accessToken, cancellationToken);
            if (response.IsErr)
                return response.Error;
            var content = Body(response.Value, "店铺列表");
            if (content.Error is not null)
                return OpResults.Err(content.Error);

            var rows = Elements(content.Value, "campaigns");
            foreach (var campaign in rows)
                if (Text(campaign, "id") is { } id && !ids.Contains(id))
                    ids.Add(id);

            var pages = Int(Child(content.Value, "pager"), "pagesCount");
            if (rows.Count == 0 || (pages is not null ? page >= pages : rows.Count < PageSize))
                break;
        }

        return ids;
    }

    private sealed record Reply(JsonElement Value, string? Error);

    /// <summary>响应内容是 JSON 文本；平台报错时 <c>status</c> 为 ERROR 并带 <c>errors</c>。</summary>
    private static Reply Body(JsonElement raw, string what)
    {
        if (Parse(raw) is not { ValueKind: JsonValueKind.Object } content)
            return new(default, $"Yandex {what}响应格式不正确。");
        if (Text(content, "status") == "ERROR" || (content.TryGetProperty("errors", out _) && !content.TryGetProperty("orders", out _) && !content.TryGetProperty("campaigns", out _)))
        {
            var message = Elements(content, "errors").Select(error => Text(error, "message") ?? Text(error, "code")).FirstOrDefault(text => text is not null);
            return new(content, $"Yandex {what}查询失败：{message ?? "未知错误"}");
        }

        return new(content, null);
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, string campaignId, out string? skipReason)
    {
        skipReason = null;
        var id = Text(row, "id");
        if (id is null)
        {
            skipReason = "列表缺少订单号";
            return null;
        }

        var lines = new List<OrderLineSnapshot>();
        var currency = Text(row, "currency");
        foreach (var item in Elements(row, "items"))
        {
            var count = Int(item, "count");
            if (count is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            lines.Add(new(null, null, Text(item, "id"), Text(item, "offerId") ?? Text(item, "shopSku"), count.Value, null, null,
                Text(item, "offerName"), null, null, Money(item, "price") ?? Money(item, "buyerPrice"), currency, null, null));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var delivery = Child(row, "delivery");
        var buyer = Child(row, "buyer");
        var status = Text(row, "status") ?? "未知";
        decimal? total = Money(row, "itemsTotal") is { } items ? items + (Money(row, "deliveryTotal") ?? 0)
            : lines.All(line => line.UnitPrice is not null) ? lines.Sum(line => line.UnitPrice!.Value * line.Quantity) : null;
        var buyerName = string.Join(' ', new[] { Text(buyer, "lastName"), Text(buyer, "firstName") }.Where(name => name is not null));
        var created = Text(row, "creationDate");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{id}", id, shop.Sid, PlatformName, status,
            new OrderTimes(TimeValue(created, TimeSource), null, null, null),
            [new PlatformOrderSnapshot(id, shop.Sid, status, Text(row, "substatus"))], lines,
            Buyer: buyerName.Length == 0 ? null : buyerName, TotalAmount: total, TotalCurrency: currency,
            Logistics: Text(delivery, "serviceName"), Details: Details(row, delivery, campaignId));
    }

    private static string? Details(JsonElement row, JsonElement delivery, string campaignId)
    {
        var details = new List<OrderDetail>();
        Add(details, "店铺编号", campaignId, "other");
        Add(details, "子状态", Text(row, "substatus"), "status");
        Add(details, "外部订单号", Text(row, "externalOrderId"), "other");
        Add(details, "支付方式", Text(row, "paymentType") is { } type ? type + (Text(row, "paymentMethod") is { } method ? "/" + method : "") : null, "other");
        Add(details, "运费", Text(row, "deliveryTotal"), "other");
        Add(details, "配送方式", Text(delivery, "dispatchType") ?? Text(delivery, "type"), "logistics");
        Add(details, "配送地区", Text(Child(delivery, "region"), "name"), "logistics");
        Add(details, "买家国家", Text(Child(delivery, "address"), "country"), "buyer");
        var shipment = Elements(delivery, "shipments").FirstOrDefault();
        Add(details, "最晚发货时间", Text(shipment, "shipmentDate"), "time");
        Add(details, "运单号", Elements(delivery, "tracks").Select(track => Text(track, "trackCode")).FirstOrDefault(code => code is not null), "logistics");
        Add(details, "实际送达日期", Text(Child(delivery, "dates"), "realDeliveryDate"), "time");
        Add(details, "过期时间", Text(row, "expiryDate"), "time");
        Add(details, "订单备注", Text(row, "notes"), "other");
        return Serialize(details);
    }

    private static string Date(DateTime value) => value.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
}
