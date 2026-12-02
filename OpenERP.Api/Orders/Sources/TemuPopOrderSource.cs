using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Temu 半托管（TemuPop）店铺订单：只传店铺 Sid，授权由旺销王托管。
/// 订单列表接口 <c>bg.order.list.v2.get</c> 每条记录是一个父订单（<c>parentOrderMap</c>）及其子订单（<c>orderList</c>），
/// 因此不再逐单读取详情。参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/temu</c>），以真实返回为准。
/// </summary>
public sealed class TemuPopOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time,
    ILogger<TemuPopOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "TemuPop";

    private const string AgentPlatform = "temupop";
    private const string ListApi = "bg.order.list.v2.get";
    // 旺销王 TemuPop 代理的区域网关（订单等区域接口必须传 area），对应店铺的 UStoken / USGlobaltoken / EUtoken。
    private static readonly string[] Areas = ["US-us", "US-global", "EU"];
    private const int PageSize = 100;
    private const int LookbackDays = 90;
    private const string TimeSource = "Temu";

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;

        report?.Invoke(new("pages", 0, 0, 0));
        var end = time.GetUtcNow();
        var window = (Start: end.AddDays(-LookbackDays), End: end);

        var batch = new Accumulator();
        var authorizedAreas = 0;
        // 订单接口必须指定区域网关；店铺只会有部分区域的授权，没有授权的区域跳过。
        foreach (var area in Areas)
        {
            var result = await ReadAreaAsync(shop, area, token.Value, window, batch, report, cancellationToken);
            if (result.IsErr && result.Error.Message == PlatformAgentApiClient.NoAreaAuthorization)
                continue;
            if (result.IsErr)
                return result.Error;
            authorizedAreas++;
        }

        if (authorizedAreas == 0)
            return OpResults.Err("该店铺没有任何区域（US、EU）的订单接口授权，请在旺销王完成区域授权后重试。");

        report?.Invoke(new("details", batch.Read, batch.Read, batch.Read));
        return new OrderImportBatch(batch.Read, batch.Orders, batch.Skipped);
    }

    private sealed class Accumulator
    {
        public int Read { get; set; }
        public List<OrderSnapshot> Orders { get; } = [];
        public Dictionary<string, int> Skipped { get; } = [];
    }

    /// <summary>读取一个区域网关下的全部订单页并累计到 <paramref name="batch"/>；店铺没有该区域授权时返回 <see cref="PlatformAgentApiClient.NoAreaAuthorization"/>。</summary>
    private async Task<OpResult<bool>> ReadAreaAsync(PlatformShopRef shop, string area, ErpAccessToken accessToken,
        (DateTimeOffset Start, DateTimeOffset End) window, Accumulator batch, Action<OrderReadProgress>? report,
        CancellationToken cancellationToken)
    {
        var areaRead = 0;
        var baseline = batch.Read;
        for (var page = 1; ; page++)
        {
            var parameters = new Dictionary<string, string>
            {
                ["pageNumber"] = page.ToString(CultureInfo.InvariantCulture),
                ["pageSize"] = PageSize.ToString(CultureInfo.InvariantCulture),
                ["createAfter"] = window.Start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ["createBefore"] = window.End.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                ["sortby"] = "createTime",
                // 旺销王自己的 TemuPopApi.GetOrdersV2 固定带这两种履约类型。
                ["fulfillmentTypeList"] = """["fulfillBySeller","fulfillByCooperativeWarehouse"]"""
            };
            var response = await agent.InvokeInAreaAsync(AgentPlatform, shop.Sid, ListApi, area, parameters, accessToken, cancellationToken);
            if (response.IsErr)
                return response.Error;

            var content = response.Value;
            // 旺销王的 TemuPop 代理把平台响应作为 JSON 字符串放在 content 里。
            if (content.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var embedded = JsonDocument.Parse(content.GetString()!);
                    content = embedded.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return OpResults.Err("Temu 订单列表响应格式不正确。");
                }
            }

            if (content.ValueKind != JsonValueKind.Object)
                return OpResults.Err("Temu 订单列表响应格式不正确。");
            // 平台报错时 success=false 且通常没有 result（只有 errorCode / errorMsg），必须先于 result 校验处理。
            content.TryGetProperty("result", out var result);
            if (Bool(content, "success") == false || Bool(result, "success") == false)
                return OpResults.Err(
                    $"Temu 订单列表查询失败：{Text(result, "errorMsg") ?? Text(content, "errorMsg") ?? Text(result, "errorCode") ?? Text(content, "errorCode") ?? "未知错误"}");
            if (result.ValueKind != JsonValueKind.Object)
                return OpResults.Err(PlatformError(content) ?? "Temu 订单列表响应格式不正确。");

            // 分页数据可能直接在 result 下，也可能再包一层 response。
            var data = result.TryGetProperty("response", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : result;
            var total = Number(data, "totalItemNum") ?? Number(data, "total") ?? 0;
            var rows = Items(data);
            foreach (var row in rows)
            {
                batch.Read++;
                areaRead++;
                var order = ToSnapshot(row, shop, out var reason);
                if (order is null)
                {
                    batch.Skipped[reason!] = batch.Skipped.GetValueOrDefault(reason!) + 1;
                    logger?.LogWarning("Temu 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(row));
                }
                else
                    batch.Orders.Add(order);
            }

            report?.Invoke(new("pages", baseline + Math.Max(total, areaRead), batch.Read, batch.Read));
            if (rows.Count < PageSize || (total > 0 && areaRead >= total))
                return true;
        }
    }

    private static OrderSnapshot? ToSnapshot(JsonElement row, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        if (!row.TryGetProperty("parentOrderMap", out var parent) || parent.ValueKind != JsonValueKind.Object)
            parent = row;
        var orderId = Text(parent, "parentOrderSn");
        if (orderId is null)
        {
            skipReason = "列表缺少订单号";
            return null;
        }

        var lines = new List<OrderLineSnapshot>();
        foreach (var item in Array(row, "orderList"))
        {
            var quantity = Number(item, "quantity");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            var product = Array(item, "productList").FirstOrDefault();
            lines.Add(new(Text(item, "goodsId"), Text(item, "orderSn"), Text(item, "skuId"),
                Text(product, "extCode"), quantity.Value, null, null, Text(item, "goodsName"), Text(item, "thumbUrl"),
                Text(item, "spec"), null, null, null, LineDetails(item)));
        }

        if (lines.Count == 0)
        {
            skipReason = "列表缺少商品行";
            return null;
        }

        var status = StatusText(Number(parent, "parentOrderStatus"));
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(Seconds(parent, "parentOrderTime"), null, Seconds(parent, "parentShippingTime"), null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, Text(parent, "parentOrderStatus"), status)], lines,
            Details: OrderDetails(parent));
    }

    private static string StatusText(int? status) => status switch
    {
        1 => "待处理",
        2 => "待发货",
        3 => "已取消",
        4 => "已发货",
        5 => "已收货",
        41 => "部分发货",
        51 => "部分收货",
        null => "未知",
        _ => $"未知({status})"
    };

    private static string? OrderDetails(JsonElement parent)
    {
        var details = new List<OrderDetail>();
        Add(details, "支付方式", Text(parent, "orderPaymentType"), "payment");
        // 官方文档只有 regionId / siteId（没有地区名称字段）。
        Add(details, "区域编号", Text(parent, "regionId"), "buyer");
        Add(details, "站点编号", Text(parent, "siteId"), "buyer");
        Add(details, "最晚发货时间", SecondsText(parent, "expectShipLatestTime"), "time");
        Add(details, "最晚送达时间", SecondsText(parent, "latestDeliveryTime"), "time");
        Add(details, "确认时间", SecondsText(parent, "parentConfirmTime"), "time");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement item)
    {
        var details = new List<OrderDetail>();
        Add(details, "子订单号", Text(item, "orderSn"), "other");
        Add(details, "履约类型", Text(item, "fulfillmentType"), "logistics");
        Add(details, "发货仓", Text(item, "inventoryDeductionWarehouseName"), "logistics");
        Add(details, "已取消数量", Text(item, "canceledQuantityBeforeShipment"), "status");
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

    /// <summary>平台时间为 10 位秒级时间戳；兼容 13 位毫秒级，统一换算成秒。</summary>
    private static long? EpochSeconds(JsonElement element, string name) =>
        Text(element, name) is { } raw && raw.All(char.IsAsciiDigit) && long.TryParse(raw, out var value)
            ? raw.Length switch { 10 => value, 13 => value / 1000, _ => null }
            : null;

    /// <summary>订单列表在 <c>pageItems</c> 下；兼容平台直接返回数组的情形。</summary>
    private static List<JsonElement> Items(JsonElement data)
    {
        foreach (var name in new[] { "pageItems", "orderList", "list" })
        {
            var items = Array(data, name);
            if (items.Count > 0)
                return items;
        }

        return [];
    }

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
