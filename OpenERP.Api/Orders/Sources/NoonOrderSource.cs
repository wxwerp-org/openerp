using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.AgentJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Noon FBPI 订单：先用 <c>ListWarehouses</c> 取店铺的全部仓库，再按仓库分页读取
/// <c>ListFbpiOrders</c>（必须带 <c>warehouse_code</c>，翻页游标 <c>next_token</c> 放在请求的查询串里）。
/// 列表已包含商品行，不再逐单读取详情。Noon 的商品行没有数量，每行是一件商品；金额是该行开票价（买家本地币种）。
/// </summary>
public sealed class NoonOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<NoonOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Noon";

    private const string AgentPlatform = "noon";
    private const string WarehouseApi = "/warehouse-platform/v1/warehouses/list";
    private const string ListApi = "/fbpi/v1/fbpi-orders/list";
    private const int PageSize = 50;
    private const int LookbackDays = 90;
    private const string TimeSource = "Noon";
    private const int MaxPages = 1000;
    private const string ItemStatusPrefix = "INTEGRATION_ITEM_STATUS_";

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;
        var accessToken = token.Value;

        report?.Invoke(new("pages", 0, 0, 0));
        var warehouses = await ReadWarehousesAsync(shop, accessToken, cancellationToken);
        if (warehouses.IsErr)
            return warehouses.Error;

        var end = time.GetUtcNow();
        var start = end.AddDays(-LookbackDays);
        var skipped = new Dictionary<string, int>();
        var orders = new Dictionary<string, OrderSnapshot>();
        var read = 0;
        foreach (var warehouse in warehouses.Value)
        {
            string? nextToken = null;
            for (var page = 0; page < MaxPages; page++)
            {
                var parameters = new Dictionary<string, object>
                {
                    ["warehouse_code"] = warehouse,
                    ["created_after"] = Iso(start),
                    ["created_before"] = Iso(end),
                    ["limit"] = PageSize
                };
                var query = new Dictionary<string, string>();
                if (nextToken is not null)
                    query["next_token"] = nextToken;

                var response = await agent.InvokeWithQueryAsync(
                    AgentPlatform, shop.Sid, ListApi, "post", parameters, query, accessToken, cancellationToken);
                if (response.IsErr)
                    return response.Error;
                var content = Content(response.Value, "订单列表");
                if (content.Error is not null)
                    return OpResults.Err(content.Error);

                var rows = Elements(content.Value, "orders");
                foreach (var row in rows)
                {
                    read++;
                    var order = ToSnapshot(row, shop, out var reason);
                    if (order is null)
                    {
                        skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                        logger?.LogWarning("Noon 订单被跳过 {Sid} {Reason}，字段 {Fields}", shop.Sid, reason, FieldNames(row));
                    }
                    else if (!orders.TryAdd(order.ErpId, order))
                    {
                        // 分页游标重复返回同一订单时只保留一份，读取数仍按平台返回的条数统计。
                        skipped["订单重复返回"] = skipped.GetValueOrDefault("订单重复返回") + 1;
                    }
                }

                report?.Invoke(new("pages", read, read, read));
                // 没有订单时 next_token 也可能非空，以 orders 为空判断结束；游标不变同样视为结束，避免死循环。
                var next = Text(content.Value, "next_token");
                if (rows.Count == 0 || next is null || next == nextToken)
                    break;
                nextToken = next;
            }
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, [.. orders.Values], skipped);
    }

    private async Task<OpResult<List<string>>> ReadWarehousesAsync(
        PlatformShopRef shop, ErpAccessToken accessToken, CancellationToken cancellationToken)
    {
        var codes = new List<string>();
        string? nextToken = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var parameters = new Dictionary<string, object>();
            if (nextToken is not null)
                parameters["next_token"] = nextToken;
            var response = await agent.InvokeJsonAsync(
                AgentPlatform, shop.Sid, WarehouseApi, parameters, accessToken, cancellationToken, "post");
            if (response.IsErr)
                return response.Error;
            var content = Content(response.Value, "仓库列表");
            if (content.Error is not null)
                return OpResults.Err(content.Error);

            foreach (var warehouse in Elements(content.Value, "warehouses"))
                if (Text(warehouse, "warehouse_code") is { } code && !codes.Contains(code))
                    codes.Add(code);

            var next = Text(content.Value, "next_token");
            if (next is null || next == nextToken)
                break;
            nextToken = next;
        }

        return codes;
    }

    private sealed record Body(JsonElement Value, string? Error);

    /// <summary>响应必须是对象；没有预期数据且带 <c>error</c> / <c>message</c> 时按平台报错处理。</summary>
    private static Body Content(JsonElement raw, string what)
    {
        if (Parse(raw) is not { ValueKind: JsonValueKind.Object } content)
            return new(default, $"Noon {what}响应格式不正确。");
        if (!content.TryGetProperty("orders", out _) && !content.TryGetProperty("warehouses", out _))
        {
            var error = Child(content, "error");
            var message = Text(error, "message") ?? Scalar(error) ?? Text(content, "message");
            if (message is not null)
                return new(content, $"Noon {what}查询失败：{message}");
        }

        return new(content, null);
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var fbpiNumber = Text(row, "fbpi_order_nr");
        if (fbpiNumber is null)
        {
            skipReason = "列表缺少订单号";
            return null;
        }

        var currency = Text(row, "currency_code");
        var lines = new List<OrderLineSnapshot>();
        var statuses = new List<string>();
        var cancelReasons = new List<string>();
        string? shipBy = null;
        foreach (var item in Elements(row, "items"))
        {
            var cancelled = Text(item, "mp_status") == "MP_ITEM_STATUS_CANCELLED";
            var status = cancelled ? "CANCELLED" : ItemStatus(Text(item, "integration_status"));
            if (!statuses.Contains(status))
                statuses.Add(status);
            if (Text(item, "cancellation_reason_code") is { } reason && !cancelReasons.Contains(reason))
                cancelReasons.Add(reason);
            if (!cancelled && Text(item, "estimated_shipping_date") is { } date && (shipBy is null || string.CompareOrdinal(date, shipBy) < 0))
                shipBy = date;

            // Noon 每个商品行是一件商品，没有数量字段。
            lines.Add(new(null, null, Text(item, "mp_item_nr"), Text(item, "partner_sku"), 1, cancelled, null,
                null, null, null, Money(item, "delivered_invoice_price"), currency, null, null));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var active = lines.Where(line => line.Disabled != true).ToList();
        decimal? total = active.All(line => line.UnitPrice is not null) ? active.Sum(line => line.UnitPrice!.Value) : null;
        var orderStatus = string.Join(',', statuses);
        var details = new List<OrderDetail>();
        Add(details, "FBPI 订单号", fbpiNumber, "other");
        Add(details, "订单来源", Text(row, "mp_code"), "other");
        Add(details, "站点国家", Text(row, "mp_country_code"), "other");
        Add(details, "买家国家", Text(row, "customer_country_code"), "buyer");
        Add(details, "履约仓库", Text(row, "warehouse_code"), "logistics");
        Add(details, "最晚发货时间", shipBy, "time");
        Add(details, "取消原因", string.Join(',', cancelReasons), "status");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{fbpiNumber}", Text(row, "mp_order_nr") ?? fbpiNumber, shop.Sid, PlatformName, orderStatus,
            new OrderTimes(TimeValue(Text(row, "order_created_at"), TimeSource), null, null, null),
            [new PlatformOrderSnapshot(fbpiNumber, shop.Sid, orderStatus, null)], lines,
            TotalAmount: total, TotalCurrency: currency, Logistics: Text(row, "warehouse_code"), Details: Serialize(details));
    }

    private static string ItemStatus(string? status)
    {
        if (status is null)
            return "CONFIRMED";
        var name = status.StartsWith(ItemStatusPrefix, StringComparison.Ordinal) ? status[ItemStatusPrefix.Length..] : status;
        return name is "UNSPECIFIED" ? "CONFIRMED" : name;
    }

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
