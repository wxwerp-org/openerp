using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Temu（全托管，旺销王平台 Temu，agent <c>temu</c>）店铺的订单。
/// 全托管没有买家订单，订单就是平台下给供应商的备货单：<c>bg.purchaseorderv2.get</c> 每条记录是一张备货单（子单号 <c>subPurchaseOrderSn</c>），
/// 商品行在 <c>skuQuantityDetailList</c>，列表已含商品行，不再逐单读取详情。
/// 半托管 TemuPop、本土 TemuLocal 是旺销王里各自独立的平台，订单接口不同（<c>bg.order.list.v2.get</c>），不能共用。
/// 2026-12-01 用真实店铺核对：全托管店铺调用 <c>bg.order.list.v2.get</c> 返回 <c>type not exists</c>。
/// </summary>
public sealed class TemuOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<TemuOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Temu";

    private const string AgentPlatform = "temu";
    private const string ListApi = "bg.purchaseorderv2.get";
    private const int PageSize = 100;
    private const int LookbackDays = 90;
    private const string TimeSource = "Temu";
    private const int PageRetries = 2;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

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
        var total = 0;
        var read = 0;
        for (var page = 1; ; page++)
        {
            var parameters = new Dictionary<string, string>
            {
                ["pageNo"] = page.ToString(CultureInfo.InvariantCulture),
                ["pageSize"] = PageSize.ToString(CultureInfo.InvariantCulture),
                // 平台时间区间为毫秒级时间戳。
                ["purchaseTimeFrom"] = start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                ["purchaseTimeTo"] = end.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
            };
            // Temu 偶发「平台繁忙 SYSTEM_EXCEPTION」，全托管一家店常有二十多页，任何一页失败都会让整次同步作废，所以单页有限重试。
            var response = await agent.InvokeAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken);
            for (var retry = 1; response.IsErr && retry <= PageRetries; retry++)
            {
                logger?.LogWarning("Temu 备货单第 {Page} 页读取失败，第 {Retry} 次重试：{Error}", page, retry, response.Error.Message);
                await Task.Delay(RetryDelay * retry, cancellationToken);
                response = await agent.InvokeAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken, cancellationToken);
            }

            if (response.IsErr)
                return response.Error;

            // 旺销王的 Temu 代理把平台响应作为 JSON 文本放在 content 里（字符串），先还原成对象。
            var content = response.Value;
            if (content.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var document = JsonDocument.Parse(content.GetString()!);
                    content = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return OpResults.Err("Temu 备货单列表响应格式不正确。");
                }
            }

            if (content.ValueKind != JsonValueKind.Object)
                return OpResults.Err("Temu 备货单列表响应格式不正确。");
            // 平台报错时 success=false 且通常没有 result（只有 errorCode / errorMsg），必须先于 result 校验处理。
            content.TryGetProperty("result", out var result);
            if (Bool(content, "success") == false || Bool(result, "success") == false)
                return OpResults.Err(
                    $"Temu 备货单列表查询失败：{Text(result, "errorMsg") ?? Text(content, "errorMsg") ?? Text(result, "errorCode") ?? Text(content, "errorCode") ?? "未知错误"}");
            if (result.ValueKind != JsonValueKind.Object)
                return OpResults.Err(PlatformError(content) ?? "Temu 备货单列表响应格式不正确。");

            total = Number(result, "total") ?? total;
            var rows = Array(result, "subOrderForSupplierList");
            foreach (var row in rows)
            {
                read++;
                var order = ToSnapshot(row, shop, out var reason);
                if (order is null)
                {
                    skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                    logger?.LogWarning("Temu 备货单被跳过 {Sid} {Reason}，字段 {Fields}", shop.Sid, reason, FieldNames(row));
                }
                else
                    orders.Add(order);
            }

            report?.Invoke(new("pages", Math.Max(total, read), read, read));
            if (rows.Count < PageSize || (total > 0 && read >= total))
                break;
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var orderId = Text(row, "subPurchaseOrderSn");
        if (orderId is null)
        {
            skipReason = "列表缺少订单号";
            return null;
        }

        var lines = new List<OrderLineSnapshot>();
        foreach (var item in Array(row, "skuQuantityDetailList"))
        {
            var quantity = Number(item, "purchaseQuantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            var thumb = Array(item, "thumbUrlList").FirstOrDefault();
            lines.Add(new(Text(row, "productId"), orderId, Text(item, "productSkuId"),
                Text(item, "extCode"), quantity.Value, null, null, Text(row, "productName"),
                thumb.ValueKind == JsonValueKind.String ? thumb.GetString() : Text(row, "productSkcPicture"),
                Text(item, "className"), null, null, null, LineDetails(item)));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var status = StatusText(Number(row, "status"));
        var deliver = row.TryGetProperty("deliverInfo", out var info) ? info : default;
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(Seconds(row, "purchaseTime"), null, Seconds(deliver, "deliverTime"), null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, Text(row, "status"), status)], lines,
            Details: OrderDetails(row, deliver));
    }

    /// <summary>备货单状态（以平台文档为准，<c>statusList</c>）。</summary>
    private static string StatusText(int? status) => status switch
    {
        0 => "待接单",
        1 => "已接单，待发货",
        2 => "已送货",
        3 => "已收货",
        4 => "已拒收",
        5 => "已验收，全部退回",
        6 => "已验收",
        7 => "已入库",
        8 => "作废",
        9 => "已超时",
        10 => "已取消", // 平台文档未列，旺销王 TemuInf 的状态表与真实店铺返回都有。
        null => "未知",
        _ => $"未知({status})"
    };

    private static string? OrderDetails(JsonElement row, JsonElement deliver)
    {
        var details = new List<OrderDetail>();
        Add(details, "母单号", Text(row, "originalPurchaseOrderSn"), "other");
        Add(details, "货品类目", Text(row, "category"), "other");
        Add(details, "结算类型", Number(row, "settlementType") switch { 0 => "采购", 1 => "备货", _ => null }, "payment");
        Add(details, "是否紧急", Number(row, "urgencyType") switch { 1 => "是", _ => null }, "status");
        Add(details, "最晚发货时间", SecondsText(deliver, "expectLatestDeliverTimeOrDefault"), "time");
        Add(details, "最晚到货时间", SecondsText(deliver, "expectLatestArrivalTimeOrDefault"), "time");
        Add(details, "收货仓", Text(deliver, "receiveWarehouseName"), "logistics");
        Add(details, "发货单号", Text(deliver, "deliveryOrderSn") ?? Text(row, "deliveryOrderSn"), "logistics");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "建议备货数量", Text(item, "adviceQuantity"), "other");
        Add(details, "已送货数量", Text(item, "deliverQuantity"), "logistics");
        Add(details, "实收合格数量", Text(item, "realReceiveAuthenticQuantity"), "status");
        Add(details, "币种", Text(item, "currencyType"), "payment");
        return Serialize(details);
    }

    private static void Add(List<OrderDetail> details, string label, string? value, string group)
    {
        if (!string.IsNullOrWhiteSpace(value))
            details.Add(new(label, value.Trim(), group));
    }

    private static string? Serialize(List<OrderDetail> details) =>
        details.Count == 0
            ? null
            : JsonSerializer.Serialize(details, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static OrderTimeValue? Seconds(JsonElement element, string name) =>
        EpochSeconds(element, name) is { } seconds ? new OrderTimeValue(seconds.ToString(CultureInfo.InvariantCulture), TimeSource) : null;

    private static string? SecondsText(JsonElement element, string name) =>
        EpochSeconds(element, name) is { } seconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : null;

    /// <summary>平台时间为 13 位毫秒级时间戳；兼容 10 位秒级，统一换算成秒。</summary>
    private static long? EpochSeconds(JsonElement element, string name) =>
        Text(element, name) is { } raw && raw.All(char.IsAsciiDigit) && long.TryParse(raw, out var value)
            ? raw.Length switch { 10 => value, 13 => value / 1000, _ => null }
            : null;

    private static string? PlatformError(JsonElement content) =>
        content.ValueKind == JsonValueKind.Object && Text(content, "errorMsg") is { } message ? $"Temu 返回错误：{message}" : null;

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
