using OpResult;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class SugumartOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(2100004, SugumartOrderSource.PlatformName, "测试店铺");
    private static readonly OrderSourceFixedTime Now = new(DateTimeOffset.Parse("2026-11-27T00:00:00Z"));

    private const string ListEmpty = """{"success":true,"content":{"success":true,"data":{"orders":[],"count":0,"limit":100,"offset":0}}}""";

    [Fact]
    public async Task Orders_are_listed_by_offset_then_read_in_detail_and_mapped_to_snapshots()
    {
        // Given 列表共 5 条分两页（第 5 条缺订单号），详情里第一单有两件商品，第二单没有商品，第三单详情缺 order，第四单商品数量缺失。
        var agent = new OrderSourceFakeAgent(
            """
            {"success":true,"content":{"success":true,"data":{"count":5,"limit":100,"offset":0,"orders":[
              {"id":"u1","ruten_order_id":"R001","status":"shipped","view_status":"shipped","total_amount":"120.00","currency":"TWD","created_at":"2026-11-20T01:02:03.456Z"},
              {"id":"u2","ruten_order_id":"R002","status":"pending_shipment","created_at":"2026-11-21T01:02:03Z"},
              {"id":"u3","ruten_order_id":"R003","status":"completed"}]}}}
            """,
            """
            {"success":true,"content":{"success":true,"data":{"count":5,"limit":100,"offset":100,"orders":[
              {"id":"u4","ruten_order_id":"R004","status":"cancelled"},
              {"status":"cancelled"}]}}}
            """,
            """
            {"success":true,"content":{"success":true,"data":{"order":{"id":"u1","ruten_order_id":"R001","status":"shipped","view_status":"shipped","buyer_name":"Buyer","recipient_name":"Recipient",
              "currency":"TWD","product_amount":"100.00","total_amount":"120.00","ruten_fee":"12.00","created_at":"2026-11-20T01:02:03.456Z","paid_at":"2026-11-20T01:05:00Z",
              "shipping_address":{"name":"Recipient","country_code":"TW"},
              "items":[
                {"id":"i1","ruten_item_id":"RI1","product_id":"p1","sku_id":"s1","sku":"SKU-A","spec_name":"Blue","item_name":"Mug","image_url":"https://img/a.jpg","quantity":2,"currency":"TWD","unit_price":"40.00","product_amount":"80.00"},
                {"id":"i2","ruten_item_id":"RI2","item_name":"Lid","quantity":1,"currency":"TWD","unit_price":"20.00","product_amount":"20.00"}],
              "fulfillment":{"fulfillment_no":"F1","status":"shipped","tracking_number":"TN1","carrier_code":"sf","transport_mode":"air","warehouse_code":"SZ","shipped_at":"2026-11-22T03:00:00Z"}}}}}
            """,
            """{"success":true,"content":{"success":true,"data":{"order":{"id":"u2","ruten_order_id":"R002","status":"pending_shipment","items":[]}}}}""",
            """{"success":true,"content":{"success":true,"data":{}}}""",
            """{"success":true,"content":{"success":true,"data":{"order":{"id":"u4","ruten_order_id":"R004","status":"cancelled","items":[{"id":"i9","item_name":"X"}]}}}}""");
        var source = new SugumartOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        // When 读取店铺订单。
        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 按 offset 翻两页，再逐单读取详情；缺订单号、缺商品行、缺详情、缺数量的订单被跳过。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(5, batch.Total);
        Assert.Single(batch.Orders);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);
        Assert.Equal(1, batch.SkipReasons["详情缺少订单"]);
        Assert.Equal(1, batch.SkipReasons["商品数量格式不正确"]);

        Assert.Equal(6, agent.Calls.Count);
        Assert.All(agent.Calls, call =>
        {
            Assert.Equal("sugumart", call.Platform);
            Assert.Equal(Shop.Sid, call.Sid);
        });
        Assert.Equal(["GET /openapi/v1/orders", "GET /openapi/v1/orders"], agent.Calls.Take(2).Select(call => call.Api));
        Assert.Equal([0, 100], agent.Calls.Take(2).Select(call => call.Parameters.GetProperty("offset").GetInt32()));
        Assert.All(agent.Calls.Take(2), call =>
        {
            Assert.Equal(100, call.Parameters.GetProperty("limit").GetInt32());
            Assert.Equal("2026-11-27T00:00:00Z", call.Parameters.GetProperty("created_to").GetString());
            Assert.Equal("2026-08-29T00:00:00Z", call.Parameters.GetProperty("created_from").GetString());
        });
        Assert.All(agent.Calls.Skip(2), call => Assert.Equal("GET /openapi/v1/orders/{order_id}", call.Api));
        Assert.Equal(["u1", "u2", "u3", "u4"], agent.Calls.Skip(2).Select(call => call.Parameters.GetProperty("order_id").GetString()));

        var order = batch.Orders[0];
        Assert.Equal("Sugumart:2100004:R001", order.ErpId);
        Assert.Equal("R001", order.OrderNumber);
        Assert.Equal("shipped", order.Status);
        Assert.Equal("Recipient", order.Buyer);
        Assert.Equal(120m, order.TotalAmount);
        Assert.Equal("TWD", order.TotalCurrency);
        Assert.Equal("sf", order.Logistics);
        Assert.Equal(new OrderTimeValue("2026-11-20T01:02:03.456Z", "Sugumart"), order.Times.Created);
        Assert.Equal(new OrderTimeValue("2026-11-20T01:05:00Z", "Sugumart"), order.Times.Paid);
        Assert.Equal(new OrderTimeValue("2026-11-22T03:00:00Z", "Sugumart"), order.Times.Dispatched);
        Assert.Contains("TN1", order.Details);
        Assert.Equal(2, order.Lines.Count);
        var line = order.Lines[0];
        Assert.Equal("p1", line.ProductId);
        Assert.Equal("s1", line.SkuId);
        Assert.Equal("SKU-A", line.SkuCode);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(40m, line.UnitPrice);
        Assert.Equal("Blue", line.Specs);
        Assert.Equal("Mug", line.Name);
        Assert.Equal("RI2", order.Lines[1].ProductId);
    }

    [Fact]
    public async Task An_empty_list_returns_an_empty_batch_without_reading_details()
    {
        var agent = new OrderSourceFakeAgent(ListEmpty);
        var source = new SugumartOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var batch = OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_platform_error_on_the_list_fails_the_whole_read()
    {
        // Given 平台返回 success=false 和错误对象。
        var agent = new OrderSourceFakeAgent("""{"success":true,"content":{"success":false,"error":{"code":"invalid_request","message":"created_from is invalid"}}}""");
        var source = new SugumartOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Contains("created_from is invalid", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task A_failed_detail_call_fails_the_whole_read()
    {
        // Given 列表成功，但详情接口返回平台错误。
        var agent = new OrderSourceFakeAgent(
            """{"success":true,"content":{"success":true,"data":{"count":1,"orders":[{"id":"u1","ruten_order_id":"R001"}]}}}""",
            """{"success":true,"content":{"success":false,"error":{"message":"order not found"}}}""");
        var source = new SugumartOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        Assert.Contains("order not found", OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task A_response_without_data_fails_the_whole_read()
    {
        var agent = new OrderSourceFakeAgent("""{"success":true,"content":{"success":true}}""");
        var source = new SugumartOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        Assert.NotEmpty(OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task An_expired_shop_authorization_is_reported_with_a_reauthorization_hint()
    {
        var agent = OrderSourceFakeAgent.Failing("该店铺的平台授权已失效，请在旺销王重新授权后重试。");
        var source = new SugumartOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Contains("重新授权", OpResultAssert.Err(result));
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_platform_authorization_error_is_reported_with_a_reauthorization_hint()
    {
        var agent = new OrderSourceFakeAgent("""{"success":true,"content":{"success":false,"error":{"code":"unauthorized","message":"access_token expired"}}}""");
        var source = new SugumartOrderSource(agent, new TestErpTokenStore("test-token"), Now);

        Assert.Contains("重新授权", OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }
}
