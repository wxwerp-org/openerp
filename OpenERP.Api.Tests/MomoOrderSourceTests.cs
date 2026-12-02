using OpResult;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class MomoOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(2100001, MomoOrderSource.PlatformName, "测试店铺");

    // 2026-11-27 08:00（台北）→ 近 90 天分成 08-30~09-28、09-29~10-28、10-29~11-27 三个 30 天窗口。
    private static readonly OrderSourceFixedTime Now = new(DateTimeOffset.Parse("2026-11-27T00:00:00Z"));

    private const string EmptyWindow = """{"content":{"errorMessage":"","pageIndex":1,"maxPerPage":100,"totalOrders":0,"listOrder":[]}}""";

    [Fact]
    public async Task Orders_are_read_by_30_day_windows_and_pages_and_mapped_to_snapshots()
    {
        // Given 第一个窗口没有订单，第二个窗口 3 单分两页（第 3 单缺少订单号，同时有一单重复出现），第三个窗口没有订单。
        var agent = new OrderSourceFakeAgent(
            EmptyWindow,
            """
            {"content":{"errorMessage":"","pageIndex":1,"maxPerPage":100,"totalOrders":4,"listOrder":[
              {"orderNo":"20260920000001","listItem":[
                {"orderSeq":"001","itemStatus":"待出货","shipStatus":"未出货","goodsNo":"TP001","goodsdtCode":"001","goodsName":"保溫杯","goodsInfo1":"藍色","goodsInfo2":"500ml","entpGoodsNo":"SKU-A","quantity":2,"orderAmount":598,"deliveryType":"Home","customerDeliveryType":"宅配","deliveryCompany":"黑貓","deliveryNo":null,"shipDate":null,"receiverName":"王小明","customerName":"王大明","customerDeliveryMessage":"晚上送","lastProcDate":"2026/09/20 10:00:00"},
                {"orderSeq":"002","itemStatus":"已出货","shipStatus":"已出货","goodsNo":"TP002","goodsdtCode":"001","goodsName":"杯蓋","quantity":1,"orderAmount":100,"shipDate":"2026/09/21 09:30:00","deliveryNo":"TN1"}]},
              {"orderNo":"20260920000002","listItem":[{"orderSeq":"001","itemStatus":"已完成","goodsNo":"TP003","goodsdtCode":"002","quantity":1,"orderAmount":50}]}]}}
            """,
            """
            {"content":{"errorMessage":"","pageIndex":2,"maxPerPage":100,"totalOrders":4,"listOrder":[
              {"orderNo":"20260920000002","listItem":[{"orderSeq":"001","quantity":1,"orderAmount":50}]},
              {"listItem":[{"orderSeq":"001","quantity":1}]},
              {"orderNo":"20260920000004","listItem":[]}]}}
            """,
            EmptyWindow);
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        // When 读取店铺订单。
        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 按窗口和页码依次请求；重复订单号只算一次，缺订单号、缺商品行的订单被跳过，其余映射为统一快照。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(4, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);

        Assert.Equal(4, agent.Calls.Count);
        Assert.All(agent.Calls, call =>
        {
            Assert.Equal("momo", call.Platform);
            Assert.Equal("/VendorApi/OrderQuery", call.Api);
            Assert.Equal("post", call.Method);
            Assert.Equal(Shop.Sid, call.Sid);
            Assert.Equal(100, call.Parameters.GetProperty("maxPerPage").GetInt32());
            Assert.Equal("OrderDate", call.Parameters.GetProperty("queryDateType").GetString());
            Assert.Equal("All", call.Parameters.GetProperty("orderStatus").GetString());
            Assert.Equal("All", call.Parameters.GetProperty("deliveryType").GetString());
            Assert.Equal("All", call.Parameters.GetProperty("storeDeliveryType").GetString());
        });
        Assert.Equal(["2026/08/30", "2026/09/29", "2026/09/29", "2026/10/29"],
            agent.Calls.Select(call => call.Parameters.GetProperty("fromDate").GetString()));
        Assert.Equal(["2026/09/28", "2026/10/28", "2026/10/28", "2026/11/27"],
            agent.Calls.Select(call => call.Parameters.GetProperty("toDate").GetString()));
        Assert.Equal([1, 1, 2, 1], agent.Calls.Select(call => call.Parameters.GetProperty("pageIndex").GetInt32()));

        var first = batch.Orders[0];
        Assert.Equal("Momo:2100001:20260920000001", first.ErpId);
        Assert.Equal("20260920000001", first.OrderNumber);
        Assert.Equal("待出货 / 已出货", first.Status);
        Assert.Equal("王小明", first.Buyer);
        Assert.Equal(698m, first.TotalAmount);
        Assert.Equal("TWD", first.TotalCurrency);
        Assert.Equal("黑貓", first.Logistics);
        Assert.Contains("客户配送需求", first.Details);
        Assert.Equal(2, first.Lines.Count);
        var line = first.Lines[0];
        Assert.Equal("TP001", line.ProductId);
        Assert.Equal("001", line.SkuId);
        Assert.Equal("SKU-A", line.SkuCode);
        Assert.Equal(2, line.Quantity);
        Assert.Equal("保溫杯", line.Name);
        Assert.Equal("藍色 / 500ml", line.Specs);
        Assert.Equal("TWD", line.Currency);
        Assert.Equal("20260920000002", batch.Orders[1].OrderNumber);
    }

    [Fact]
    public async Task Times_are_normalized_so_the_order_store_can_parse_them()
    {
        // Given 平台用 yyyy/MM/dd HH:mm:ss 表示出货日期。
        var agent = new OrderSourceFakeAgent(
            """{"content":{"errorMessage":"","totalOrders":1,"listOrder":[{"orderNo":"1","listItem":[{"quantity":1,"orderAmount":10,"shipDate":"2026/09/21 09:30:00"}]}]}}""",
            EmptyWindow, EmptyWindow);
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 出货时间改成 yyyy-MM-dd HH:mm:ss（订单存储按该格式解析），订单查询没有下单时间。
        var order = Assert.Single(OpResultAssert.Ok(result).Orders);
        Assert.Equal(new OrderTimeValue("2026-09-21 09:30:00", "Momo"), order.Times.Dispatched);
        Assert.Null(order.Times.Created);
    }

    [Fact]
    public async Task An_order_with_a_missing_quantity_is_skipped()
    {
        var agent = new OrderSourceFakeAgent(
            """{"content":{"errorMessage":"","totalOrders":1,"listOrder":[{"orderNo":"1","listItem":[{"goodsNo":"TP1","orderAmount":10}]}]}}""",
            EmptyWindow, EmptyWindow);
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var batch = OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(1, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Equal(1, batch.SkipReasons["商品数量格式不正确"]);
    }

    [Fact]
    public async Task Empty_windows_return_an_empty_batch()
    {
        // Given 三个窗口都没有订单。
        var agent = new OrderSourceFakeAgent(EmptyWindow, EmptyWindow, EmptyWindow);
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var batch = OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 每个窗口只请求一次，得到空批次。
        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
        Assert.Equal(3, agent.Calls.Count);
    }

    [Fact]
    public async Task A_platform_error_message_fails_the_whole_read()
    {
        // Given 平台在 errorMessage 里报告失败。
        var agent = new OrderSourceFakeAgent("""{"content":{"errorMessage":"查詢區間超過30日","totalOrders":0}}""");
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 整个读取失败，并带上平台的错误信息。
        Assert.Contains("查詢區間超過30日", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task A_response_without_the_order_list_fails_the_whole_read()
    {
        var agent = new OrderSourceFakeAgent("""{"content":{"errorMessage":""}}""");
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        Assert.NotEmpty(OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task An_expired_shop_authorization_is_reported_with_a_reauthorization_hint()
    {
        // Given 旺销王告知店铺授权已失效。
        var agent = OrderSourceFakeAgent.Failing("该店铺的平台授权已失效，请在旺销王重新授权后重试。");
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 提示原样传给用户，不继续请求。
        Assert.Contains("重新授权", OpResultAssert.Err(result));
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_platform_authorization_error_is_reported_with_a_reauthorization_hint()
    {
        var agent = new OrderSourceFakeAgent("""{"content":{"errorMessage":"Unauthorized: token expired"}}""");
        var source = new MomoOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        Assert.Contains("重新授权", OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }
}
