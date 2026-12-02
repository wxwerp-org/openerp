using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenERP.Api.Erp;
using OpResult;
using static OpenERP.Api.Orders.Sources.PlatformJson;

namespace OpenERP.Api.Orders.Sources;

/// <summary>
/// 通过旺销王「平台接口」读取 Voghion 订单：只传店铺 Sid，授权由旺销王托管。
/// 订单列表 <c>/order/orderList</c> 没有分页和时间范围参数，只能按订单状态筛选，返回的是订单明细行（每行一个商品），
/// 因此按状态逐个查询，再按主单号 <c>orderId</c> 合并成订单；列表已含商品与金额，不再读取详情。
/// 参数、字段以旺销王平台接口文档为准（<c>apiSchemas/platform/voghion/orderorderlist</c>），以真实返回为准。
/// </summary>
public sealed class VoghionOrderSource(
    IPlatformAgentApiClient agent, IErpTokenStore tokens,
    ILogger<VoghionOrderSource>? logger = null) : IPlatformOrderSource
{
    public const string PlatformName = "Voghion";

    private const string AgentPlatform = "voghion";
    private const string ListApi = "/order/orderList";
    private const string Operator = "OpenERP";
    private const string TimeSource = "Voghion";
    private const string SuccessCode = "0000";

    /// <summary>平台订单状态：10 待发货、20 已发货、30 已完成、40 已取消、50 待退款、60 退款中、70 已退款。</summary>
    private static readonly (int Code, string Text)[] Statuses =
        [(10, "待发货"), (20, "已发货"), (30, "已完成"), (40, "已取消"), (50, "待退款"), (60, "退款中"), (70, "已退款")];

    public string Platform => PlatformName;

    public async Task<OpResult<OrderImportBatch>> ReadOrdersAsync(
        PlatformShopRef shop, Action<OrderReadProgress>? report, CancellationToken cancellationToken)
    {
        var token = await tokens.GetAsync(cancellationToken);
        if (token.IsErr)
            return token.Error;

        var accessToken = token.Value;
        report?.Invoke(new("pages", 0, 0, 0));

        var skipped = new Dictionary<string, int>();
        var orders = new List<OrderSnapshot>();
        var groups = new Dictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        var detailIds = new HashSet<string>(StringComparer.Ordinal);
        var read = 0;
        foreach (var (code, _) in Statuses)
        {
            var parameters = new Dictionary<string, object> { ["operator"] = Operator, ["status"] = code };
            var response = await agent.InvokeJsonAsync(AgentPlatform, shop.Sid, ListApi, parameters, accessToken,
                cancellationToken, "post");
            if (response.IsErr)
                return response.Error;

            var content = Unwrap(response.Value, "Voghion 订单列表响应格式不正确。");
            if (content.IsErr)
                return content.Error;
            var rtnCode = Text(content.Value, "rtn_code");
            if (Child(content.Value, "success").ValueKind == JsonValueKind.False || (rtnCode is not null && rtnCode != SuccessCode))
                return OpResults.Err(PlatformFailure.Message("Voghion", "订单列表", Text(content.Value, "rtn_msg") ?? rtnCode));

            // 文档里 data 是明细数组，示例里又多包了一层 data.data，两种都接受。
            var data = Child(content.Value, "data");
            if (data.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                return OpResults.Err("Voghion 订单列表响应缺少 data。");
            var rows = data.ValueKind == JsonValueKind.Array ? [.. data.EnumerateArray()] : Array(data, "data");
            foreach (var row in rows)
            {
                var orderId = Text(row, "orderId");
                if (orderId is null)
                {
                    read++;
                    skipped["列表缺少订单号"] = skipped.GetValueOrDefault("列表缺少订单号") + 1;
                    logger?.LogWarning("Voghion 订单被跳过 {Sid}，订单字段 {Fields}", shop.Sid, FieldNames(row));
                    continue;
                }

                // 同一明细不会重复计入（不同状态查询的结果互不重叠，仍按明细号去重防止平台重复返回）。
                if (Text(row, "orderDetailId") is { } detailId && !detailIds.Add(detailId))
                    continue;
                if (!groups.TryGetValue(orderId, out var group))
                {
                    groups[orderId] = group = [];
                    read++;
                }

                group.Add(row);
            }

            report?.Invoke(new("pages", read, read, read));
        }

        foreach (var (orderId, rows) in groups)
        {
            var order = ToSnapshot(orderId, rows, shop, out var reason);
            if (order is null)
            {
                skipped[reason!] = skipped.GetValueOrDefault(reason!) + 1;
                logger?.LogWarning("Voghion 订单被跳过 {Sid} {Reason}，订单字段 {Fields}", shop.Sid, reason, FieldNames(rows[0]));
            }
            else
                orders.Add(order);
        }

        report?.Invoke(new("details", read, read, read));
        return new OrderImportBatch(read, orders, skipped);
    }

    private static OrderSnapshot? ToSnapshot(string orderId, List<JsonElement> rows, PlatformShopRef shop, out string? skipReason)
    {
        skipReason = null;
        var lines = new List<OrderLineSnapshot>();
        foreach (var row in rows)
        {
            var quantity = Number(row, "num");
            if (quantity is null or < 0)
            {
                skipReason = "商品数量格式不正确";
                return null;
            }

            lines.Add(new(Text(row, "goodsId"), null, Text(row, "skuId"), Text(row, "shopSkuId"), quantity.Value, null, null,
                Text(row, "goodsName"), null, null, Decimal(row, "price"), Text(row, "currency"), null, LineDetails(row)));
        }

        var first = rows[0];
        var statusCode = Text(first, "orderStatus");
        var status = Statuses.FirstOrDefault(item => item.Code.ToString() == statusCode).Text ?? statusCode ?? "未知";
        var amounts = rows.Select(row => Decimal(row, "settlePrice")).ToList();
        decimal? total = amounts.All(amount => amount is not null) ? amounts.Sum(amount => amount!.Value) : null;
        // 列表没有下单时间，只有支付成功、分配成功时间。
        return new OrderSnapshot(
            $"{PlatformName}:{shop.Sid}:{orderId}", orderId, shop.Sid, PlatformName, status,
            new OrderTimes(null, PlatformTime.Value(Text(first, "paySuccessTime"), TimeSource), null, null),
            [new PlatformOrderSnapshot(orderId, shop.Sid, statusCode, status)], lines,
            Buyer: Text(first, "recipientName"), TotalAmount: total, TotalCurrency: total is null ? null : Text(first, "currency"),
            Details: OrderDetails(first));
    }

    private static string? OrderDetails(JsonElement first)
    {
        var details = new List<OrderDetail>();
        Add(details, "分配成功时间", Text(first, "confirmTime"), "time");
        Add(details, "最晚发货时间", Text(first, "deliveryDeadline"), "time");
        Add(details, "收货地址", Text(first, "recipientAddress"), "buyer");
        return Serialize(details);
    }

    private static string? LineDetails(JsonElement row)
    {
        var details = new List<OrderDetail>();
        Add(details, "订单明细号", Text(row, "orderDetailId"), "other");
        Add(details, "商家商品编号", Text(row, "shopGoodsId"), "other");
        Add(details, "明细总价", Text(row, "settlePrice"), "payment");
        return Serialize(details);
    }
}
