using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.AgentJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Takealot 销售明细 <c>GET /sales</c>：Takealot 没有订单列表接口，一行是订单里的一件商品明细
/// （<c>order_item_id</c>），同一订单（<c>order_id</c>）的多行读完所有分页后归并成一个订单。
/// 日期条件按南非时间（SAST，UTC+2）的日期传，翻页用 <c>continuation_token</c>；金额币种固定为南非兰特（ZAR）。
/// 读取总数按订单计（不是明细行数），缺少订单号的明细行逐行计入跳过。
/// </summary>
public sealed class TakealotOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<TakealotOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Takealot";

    private const string AgentPlatform = "takealot";
    private const string ListApi = "resources.sales.Sales.on_get";
    private const int PageSize = 100;
    private const int LookbackDays = 90;
    private const string TimeSource = "Takealot";
    private const string Currency = "ZAR";
    private const int MaxPages = 1000;
    private static readonly TimeSpan SouthAfricaOffset = TimeSpan.FromHours(2);

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;
        var accessToken = token.Value;

        report?.Invoke(new("pages", 0, 0, 0));
        var today = time.GetUtcNow().ToOffset(SouthAfricaOffset).Date;
        var skipped = new Dictionary<string, int>();
        var groups = new Dictionary<string, List<JsonElement>>();
        var rowCount = 0;
        string? continuation = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var query = new Dictionary<string, object>
            {
                ["limit"] = PageSize,
                ["order_date__gte"] = Date(today.AddDays(-LookbackDays)),
                ["order_date__lte"] = Date(today)
            };
            if (continuation is not null)
                query["continuation_token"] = continuation;

            var response = await agent.InvokeJsonAsync(
                AgentPlatform, shop.Sid, ListApi, new Dictionary<string, object> { ["query"] = query }, accessToken, cancellationToken);
            if (response.IsErr)
                return response.Error;
            if (Parse(response.Value) is not { ValueKind: JsonValueKind.Object } content)
                return OpResults.Err("Takealot 销售明细响应格式不正确。");
            if (!content.TryGetProperty("items", out _) && (Text(content, "message") ?? Text(content, "detail")) is { } error)
                return OpResults.Err($"Takealot 销售明细查询失败：{error}");

            var rows = Elements(content, "items");
            foreach (var row in rows)
            {
                rowCount++;
                if (Text(row, "order_id") is { } orderId)
                {
                    if (!groups.TryGetValue(orderId, out var group))
                        groups[orderId] = group = [];
                    group.Add(row);
                }
                else
                {
                    skipped["明细缺少订单号"] = skipped.GetValueOrDefault("明细缺少订单号") + 1;
                    logger?.LogWarning("Takealot 销售明细被跳过 {Sid} 明细缺少订单号，字段 {Fields}", shop.Sid, FieldNames(row));
                }
            }

            report?.Invoke(new("pages", rowCount, rowCount, rowCount));
            var next = Text(content, "continuation_token");
            if (rows.Count == 0 || next is null || next == continuation)
                break;
            continuation = next;
        }

        var orders = new List<OrderSnapshot>();
        foreach (var (orderId, rows) in groups)
        {
            var order = ToSnapshot(orderId, rows, shop, out var reason);
            if (order is null)
            {
                skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                logger?.LogWarning("Takealot 订单被跳过 {Sid} {Reason}", shop.Sid, reason);
            }
            else
                orders.Add(order);
        }

        var total = groups.Count + skipped.GetValueOrDefault("明细缺少订单号");
        report?.Invoke(new("details", total, total, total));
        return new OrderImportBatch(total, orders, skipped);
    }

    private static OrderSnapshot? ToSnapshot(string orderId, List<JsonElement> rows, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var lines = new List<OrderLineSnapshot>();
        var statuses = new List<string>();
        foreach (var row in rows)
        {
            var quantity = Text(row, "quantity") is null ? 1 : Int(row, "quantity");
            if (quantity is null or < 0)
            {
                skipReason = "销售明细数量格式不正确";
                return null;
            }

            var status = Text(row, "sale_status");
            if (status is not null && !statuses.Contains(status))
                statuses.Add(status);
            // selling_price 是该销售商品的单价（南非兰特），乘以数量得到该行金额。
            lines.Add(new(Text(row, "tsin_id"), null, Text(row, "order_item_id"), Text(row, "sku"), quantity.Value,
                status is not null && status.Contains("cancel", StringComparison.OrdinalIgnoreCase), null,
                null, null, null, Money(row, "selling_price"), Currency, null, null));
        }

        decimal? total = lines.All(line => line.UnitPrice is not null) ? lines.Sum(line => line.UnitPrice!.Value * line.Quantity) : null;
        var orderStatus = statuses.Count == 0 ? "未知" : string.Join(',', statuses);
        var created = rows.Select(row => Text(row, "order_date")).Where(date => date is not null).Order(StringComparer.Ordinal).FirstOrDefault();
        var fees = rows.Select(row => Money(row, "total_fees")).Where(fee => fee is not null).ToList();
        var details = new List<OrderDetail>();
        Add(details, "销售区域", string.Join(',', rows.Select(row => Text(row, "sales_region")).Where(region => region is not null).Distinct()), "other");
        Add(details, "库存来源区域", string.Join(',', rows.Select(row => Text(row, "stock_source_region")).Where(region => region is not null).Distinct()), "logistics");
        Add(details, "手续费合计", fees.Count == 0 ? null : fees.Sum()!.Value.ToString(CultureInfo.InvariantCulture), "other");
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, orderStatus,
            new OrderTimes(TimeValue(created, TimeSource), null, null, null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, orderStatus, null)], lines,
            TotalAmount: total, TotalCurrency: Currency, Details: Serialize(details));
    }

    private static string Date(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
