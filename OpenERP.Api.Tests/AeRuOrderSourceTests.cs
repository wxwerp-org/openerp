using OpResult;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class AeRuOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(2100003, AeRuOrderSource.PlatformName, "测试店铺");
    private static readonly DateTimeOffset NowValue = DateTimeOffset.Parse("2026-11-27T00:00:00Z");
    private static readonly OrderSourceFixedTime Now = new(NowValue);

    [Fact]
    public async Task Orders_are_read_page_by_page_and_mapped_to_snapshots()
    {
        // Given 共 5 单分两页：第一页 3 单（含一单缺订单号），第二页 2 单（一单没有商品行，一单商品数量缺失）。
        var agent = new OrderSourceFakeAgent(
            """
            {"success":true,"content":{"data":{"total_count":5,"orders":[
              {"id":2611270001,"created_at":"2026-11-26T17:51:21.121866+08:00","paid_at":"2026-11-26T17:51:42+08:00","updated_at":"2026-11-27T01:00:00+08:00",
               "status":"InProgress","payment_status":"Paid","delivery_status":"Init","order_display_status":"WaitingForShipping","antifraud_status":"Passed","cut_off_date":"2026-11-28T00:00:00+08:00",
               "delivery_info":{"country":"RU","receiver":{"name":"Иван"}},"total_amount":3998,
               "order_lines":[
                 {"id":11,"item_id":"1005001","sku_id":"12000001","sku_code":"SKU-A","name":"Mug","img_url":"https://img/a.jpg","item_price":1999,"currency":"RUB","quantity":2,"properties":["Color: Blue","Size: M"],"issue_status":"NoDispute"}]},
              {"id":2611270002,"status":"Finished","order_lines":[{"id":12,"sku_id":"s2","item_price":500,"currency":"RUB","quantity":1}],"total_amount":500},
              {"status":"Cancelled","order_lines":[{"id":13,"quantity":1}]}]}}}
            """,
            """
            {"success":true,"content":{"data":{"total_count":5,"orders":[
              {"id":2611270004,"status":"Created","order_lines":[]},
              {"id":2611270005,"status":"Created","order_lines":[{"id":14,"sku_id":"s5"}]}]}}}
            """);
        var source = new AeRuOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        // When 读取店铺订单。
        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 页码从 1 递增；缺订单号、缺商品行、缺数量的订单被跳过；金额由分换算成元。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(5, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);
        Assert.Equal(1, batch.SkipReasons["商品数量格式不正确"]);

        Assert.Equal(2, agent.Calls.Count);
        Assert.Equal([1, 2], agent.Calls.Select(call => call.Parameters.GetProperty("page").GetInt32()));
        Assert.All(agent.Calls, call =>
        {
            Assert.Equal("aeru", call.Platform);
            Assert.Equal("/seller-api/v1/order/get-order-list", call.Api);
            Assert.Equal("post", call.Method);
            Assert.Equal(Shop.Sid, call.Sid);
            Assert.Equal(50, call.Parameters.GetProperty("page_size").GetInt32());
            Assert.Equal("2026-11-27T00:00:00Z", call.Parameters.GetProperty("date_end").GetString());
            Assert.Equal("2026-08-29T00:00:00Z", call.Parameters.GetProperty("date_start").GetString());
        });

        var first = batch.Orders[0];
        Assert.Equal("AeRu:2100003:2611270001", first.ErpId);
        Assert.Equal("2611270001", first.OrderNumber);
        Assert.Equal("InProgress", first.Status);
        Assert.Equal("Init", first.PlatformOrders[0].StatusText);
        Assert.Equal("Иван", first.Buyer);
        Assert.Equal(39.98m, first.TotalAmount);
        Assert.Equal("RUB", first.TotalCurrency);
        Assert.Contains("支付状态", first.Details);
        var line = Assert.Single(first.Lines);
        Assert.Equal("1005001", line.ProductId);
        Assert.Equal("12000001", line.SkuId);
        Assert.Equal("SKU-A", line.SkuCode);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(19.99m, line.UnitPrice);
        Assert.Equal("RUB", line.Currency);
        Assert.Equal("Color: Blue / Size: M", line.Specs);
        Assert.Equal("https://img/a.jpg", line.ImageUrl);
        Assert.Equal("2611270002", batch.Orders[1].OrderNumber);
    }

    [Fact]
    public async Task Time_stamps_keep_the_platform_offset_so_the_order_store_can_parse_them()
    {
        var agent = new OrderSourceFakeAgent(
            """{"success":true,"content":{"data":{"total_count":1,"orders":[{"id":1,"created_at":"2026-11-26T17:51:21.121866+08:00","paid_at":"2026-11-26T09:51:42Z","order_lines":[{"quantity":1}]}]}}}""");
        var source = new AeRuOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var order = Assert.Single(OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);

        Assert.Equal(new OrderTimeValue("2026-11-26T17:51:21.121866+08:00", "AeRu"), order.Times.Created);
        Assert.Equal(new OrderTimeValue("2026-11-26T09:51:42Z", "AeRu"), order.Times.Paid);
    }

    [Fact]
    public async Task An_empty_result_returns_an_empty_batch()
    {
        var agent = new OrderSourceFakeAgent("""{"success":true,"content":{"data":{"total_count":0,"orders":[]}}}""");
        var source = new AeRuOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var batch = OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_platform_error_fails_the_whole_read()
    {
        // Given 平台在 error 里报告失败（对象或文本）。
        var agent = new OrderSourceFakeAgent("""{"success":true,"content":{"error":{"code":"InvalidParameter","message":"page_size must be less than 100"}}}""");
        var source = new AeRuOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Contains("page_size must be less than 100", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task A_response_without_data_fails_the_whole_read()
    {
        var agent = new OrderSourceFakeAgent("""{"success":true,"content":{}}""");
        var source = new AeRuOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        Assert.NotEmpty(OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task An_expired_shop_authorization_is_reported_with_a_reauthorization_hint()
    {
        var agent = OrderSourceFakeAgent.Failing("该店铺的平台授权已失效，请在旺销王重新授权后重试。");
        var source = new AeRuOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Contains("重新授权", OpResultAssert.Err(result));
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_platform_authorization_error_is_reported_with_a_reauthorization_hint()
    {
        var agent = new OrderSourceFakeAgent("""{"success":true,"content":{"error":"Unauthorized"}}""");
        var source = new AeRuOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        Assert.Contains("重新授权", OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }
}
