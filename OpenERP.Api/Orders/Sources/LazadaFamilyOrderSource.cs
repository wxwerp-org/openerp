using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.PlatformJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// Lazada 与 Daraz 共用的订单读取：Daraz 是 Lazada 开放平台的衍生站点，订单列表 <c>/orders/get</c>、
/// 商品明细 <c>/orders/items/get</c> 的参数和响应结构一致。列表只有订单本身（金额、状态、地址），
/// 商品行需要用订单号（每次最多 50 个）另行读取，且平台每个商品件一行，按 SKU 合并成数量。
/// 参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/lazada</c>、<c>daraz</c>），以真实返回为准。
/// </summary>
public abstract partial class LazadaFamilyOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time, ILogger? logger,
    string platformName, string agentPlatform) : IPlatformOrderSource
{
    private const string ListApi = "/orders/get";
    private const string ItemsApi = "/orders/items/get";
    private const int PageSize = 100;
    private const int ItemsBatchSize = 50;
    private const int LookbackDays = 90;
    private const int MaxPages = 1000;
    private const string AuthorizationExpired = "该店铺的平台授权已失效，请在旺销王重新授权后重试。";

    public string Platform => platformName;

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

        // 1) 按创建时间升序翻页取订单（升序时新订单只会追加在末尾，偏移翻页不会漏单）。
        var rows = new List<JsonElement>();
        var total = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var parameters = new Dictionary<string, string>
            {
                ["created_after"] = Iso(start),
                ["created_before"] = Iso(end),
                ["sort_by"] = "created_at",
                ["sort_direction"] = "ASC",
                ["offset"] = rows.Count.ToString(CultureInfo.InvariantCulture),
                ["limit"] = PageSize.ToString(CultureInfo.InvariantCulture)
            };
            var response = await agent.InvokeAsync(agentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken);
            var content = Content(response, "订单列表");
            if (content.IsErr)
                return content.Error;
            var data = Child(content.Value, "data");
            if (data.ValueKind != JsonValueKind.Object)
                return OpResults.Err($"{platformName} 订单列表响应缺少 data。");

            total = Number(data, "countTotal") ?? total;
            var pageRows = Array(data, "orders");
            rows.AddRange(pageRows);
            report?.Invoke(new("pages", Math.Max(total, rows.Count), rows.Count, rows.Count));
            if (pageRows.Count == 0 || (total > 0 ? rows.Count >= total : pageRows.Count < PageSize))
                break;
        }

        // 2) 分批读取商品明细：order_id → 商品行。
        var ids = rows.Select(row => Text(row, "order_id")).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var items = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        var processed = 0;
        foreach (var batch in ids.Chunk(ItemsBatchSize))
        {
            var parameters = new Dictionary<string, string> { ["order_ids"] = $"[{string.Join(',', batch)}]" };
            var response = await agent.InvokeAsync(agentPlatform, shop.Sid, ItemsApi, parameters, accessToken, cancellationToken);
            var content = Content(response, "订单商品");
            if (content.IsErr)
                return content.Error;

            foreach (var group in Array(content.Value, "data"))
            {
                if (Array(group, "order_items") is { Count: > 0 } grouped && Text(group, "order_id") is { } id)
                    items[id] = grouped;
                // 兼容平台直接返回扁平的商品行（每行自带 order_id）。
                else if (Text(group, "order_item_id") is not null && Text(group, "order_id") is { } flatId)
                {
                    if (!items.TryGetValue(flatId, out var list))
                        items[flatId] = list = [];
                    list.Add(group);
                }
            }

            processed += batch.Length;
            report?.Invoke(new("details", rows.Count, rows.Count, processed));
        }

        var skipped = new Dictionary<string, int>();
        var orders = new List<OrderSnapshot>();
        foreach (var row in rows)
        {
            var orderId = Text(row, "order_id");
            var order = orderId is null ? null : ToSnapshot(row, orderId, items.GetValueOrDefault(orderId) ?? [], shop);
            if (order is null)
            {
                var reason = orderId is null ? "列表缺少订单号" : "详情缺少商品行";
                skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
                logger?.LogWarning("{Platform} 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", platformName, shop.Sid, reason, FieldNames(row));
            }
            else
                orders.Add(order);
        }

        return new OrderImportBatch(rows.Count, orders, skipped);
    }

    /// <summary>取出平台响应；平台错误形如 <c>{"code":"IllegalAccessToken","message":"…"}</c>，成功时 <c>code</c> 为 "0"。</summary>
    private OpResult<JsonElement> Content(OpResult<JsonElement> response, string what)
    {
        if (response.IsErr)
            return response.Error;
        var content = Unwrap(response.Value, $"{platformName} {what}响应格式不正确。");
        if (content.IsErr)
            return content;

        var code = Text(content.Value, "code");
        if (code is null or "0")
            return content;
        if (code.Contains("AccessToken", StringComparison.OrdinalIgnoreCase) || code.Contains("InvalidToken", StringComparison.OrdinalIgnoreCase))
            return OpResults.Err(AuthorizationExpired);
        return OpResults.Err($"{platformName} {what}查询失败：{Text(content.Value, "message") ?? code}");
    }

    private OrderSnapshot? ToSnapshot(JsonElement row, string orderId, List<JsonElement> items, PlatformShopRef shop)
    {
        // 平台每个商品件一行（各有商品行 ID），按 SKU 合并成数量。
        var lines = new List<OrderLineSnapshot>();
        foreach (var group in items.GroupBy(item => (Text(item, "sku_id"), Text(item, "shop_sku") ?? Text(item, "sku"))))
        {
            var first = group.First();
            lines.Add(new(Text(first, "product_id"), null, group.Key.Item1, Text(first, "sku") ?? Text(first, "shop_sku"),
                group.Count(), null, null, Text(first, "name"), Text(first, "product_main_image"), Text(first, "variation"),
                Decimal(first, "paid_price") ?? Decimal(first, "item_price"), Text(first, "currency"),
                Text(first, "shipment_provider"), LineDetails(first)));
        }

        if (lines.Count == 0)
            return null;

        var statuses = Array(row, "statuses").Select(status => status.ValueKind == JsonValueKind.String ? status.GetString() : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var status = statuses.Count == 0 ? "未知" : string.Join(',', statuses);
        var currency = lines.Select(line => line.Currency).FirstOrDefault(value => value is not null);
        var total = Decimal(row, "price") ?? (lines.All(line => line.UnitPrice is not null)
            ? lines.Sum(line => line.UnitPrice!.Value * line.Quantity)
            : null);
        var address = Child(row, "address_shipping");
        var buyer = string.Join(' ', new[] { Text(address, "first_name"), Text(address, "last_name") }.OfType<string>());
        if (buyer.Length == 0)
            buyer = string.Join(' ', new[] { Text(row, "customer_first_name"), Text(row, "customer_last_name") }.OfType<string>());

        return new OrderSnapshot(
            $"{platformName}:{shop.Sid}:{orderId}", Text(row, "order_number") ?? orderId, shop.Sid, platformName, status,
            new OrderTimes(TimeValue(Text(row, "created_at")), null, null, null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, status, null)], lines,
            Buyer: buyer.Length == 0 ? null : buyer, TotalAmount: total, TotalCurrency: currency,
            Logistics: lines.Select(line => line.Logistics).FirstOrDefault(name => name is not null),
            Details: OrderDetails(row));
    }

    private string? OrderDetails(JsonElement row)
    {
        var details = new List<OrderDetail>();
        Add(details, "支付方式", Text(row, "payment_method"), "payment");
        Add(details, "运费", Text(row, "shipping_fee"), "payment");
        Add(details, "优惠合计", Text(row, "voucher"), "payment");
        Add(details, "平台优惠", Text(row, "voucher_platform"), "payment");
        Add(details, "卖家优惠", Text(row, "voucher_seller"), "payment");
        Add(details, "城市", Text(Child(row, "address_shipping"), "city"), "buyer");
        Add(details, "国家", Text(Child(row, "address_shipping"), "country"), "buyer");
        Add(details, "买家留言", Text(row, "buyer_note"), "buyer");
        Add(details, "卖家备注", Text(row, "remarks"), "other");
        Add(details, "承诺发货时间", TimeText(Text(row, "promised_shipping_times")), "time");
        Add(details, "更新时间", TimeText(Text(row, "updated_at")), "time");
        Add(details, "商品数", Text(row, "items_count"), "other");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "商品状态", Text(item, "status"), "status");
        Add(details, "原价", Text(item, "item_price"), "price");
        Add(details, "运单号", Text(item, "tracking_code"), "logistics");
        Add(details, "包裹号", Text(item, "package_id"), "logistics");
        Add(details, "发货类型", Text(item, "shipping_type"), "logistics");
        Add(details, "物流等级", Text(item, "shipping_provider_type"), "logistics");
        Add(details, "取消/退货原因", Text(item, "reason"), "status");
        Add(details, "退货状态", Text(item, "return_status"), "status");
        return Serialize(details);
    }

    /// <summary>平台时间形如 <c>2026-11-30 12:00:00 +0800</c>；统一成存储可识别的 <c>2026-11-30T12:00:00+08:00</c>，无法识别时不保存。</summary>
    internal static string? TimeText(string? raw)
    {
        if (raw is null || TimePattern().Match(raw.Trim()) is not { Success: true } match)
            return null;
        var offset = match.Groups["offset"].Value;
        offset = offset switch
        {
            "" => "",
            "Z" => "Z",
            _ => offset.Contains(':') ? offset : $"{offset[..3]}:{offset[3..]}"
        };
        return $"{match.Groups["date"].Value}T{match.Groups["time"].Value}{offset}";
    }

    private OrderTimeValue? TimeValue(string? raw) => TimeText(raw) is { } text ? new OrderTimeValue(text, platformName) : null;

    private static string Iso(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^(?<date>\d{4}-\d{2}-\d{2})[ T](?<time>\d{2}:\d{2}:\d{2})\s*(?<offset>Z|[+-]\d{2}:?\d{2})?$")]
    private static partial Regex TimePattern();
}

/// <summary>Lazada 站点订单。</summary>
public sealed class LazadaOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time, ILogger<LazadaOrderSource>? logger = null)
    : LazadaFamilyOrderSource(agent, tokens, time, logger, PlatformName, "lazada")
{
    public const string PlatformName = "Lazada";
}

/// <summary>Daraz 站点订单。</summary>
public sealed class DarazOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time, ILogger<DarazOrderSource>? logger = null)
    : LazadaFamilyOrderSource(agent, tokens, time, logger, PlatformName, "daraz")
{
    public const string PlatformName = "Daraz";
}
