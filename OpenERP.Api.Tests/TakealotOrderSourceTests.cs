using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class TakealotOrderSourceTests
{
    private const string Sales = "resources.sales.Sales.on_get";
    private const string AuthExpired = "该店铺的平台授权已失效，请在旺销王重新授权后重试。";
    private static readonly PlatformShopRef Shop = new(4001, TakealotOrderSource.PlatformName, "Takealot 测试店");
    // 协调世界时 2026-11-26 23:30 在南非（UTC+2）已经是 11-27。
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-26T23:30:00Z");

    private static TakealotOrderSource Source(JsonScriptedAgent agent) =>
        new(agent, new TestErpTokenStore("test-token"), new ScriptedClock(Now));

    // 旺销王把 Takealot 的响应正文作为 JSON 文本放在 content 里。
    private static string Page(string json) => JsonScriptedAgent.Embedded(json);

    private const string RowsOfTwoOrders =
        """{"items":[{"order_id":9001,"order_item_id":1,"order_date":"2026-11-20 10:00:00","sale_status":"Shipped to Customer","offer_id":5,"tsin_id":77,"sku":"SKU-A","selling_price":100,"quantity":2,"total_fees":12.5,"sales_region":"JHB","stock_source_region":"CPT"},{"order_id":9002,"order_item_id":2,"order_date":"2026-11-21 09:00:00","sale_status":"Preparing for Customer","sku":"SKU-B","selling_price":50,"quantity":1}],"continuation_token":"c1"}""";

    [Fact]
    public async Task Sales_lines_of_the_same_order_across_pages_become_one_order()
    {
        // Given 第二页再出现订单 9001 的另一行，并带一行没有订单号的明细。
        var agent = new JsonScriptedAgent().Respond(Sales,
            Page(RowsOfTwoOrders),
            Page("""{"items":[{"order_id":9001,"order_item_id":3,"order_date":"2026-11-20 10:00:00","sale_status":"Shipped to Customer","sku":"SKU-C","selling_price":30,"quantity":1,"total_fees":2.5},{"order_item_id":4,"selling_price":9,"quantity":1}]}"""));

        // When 读取店铺订单。
        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 按订单归并：读取数 = 订单数 + 缺订单号的明细行。
        Assert.Equal(3, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["明细缺少订单号"]);
        var query = agent.Calls.Select(call => call.Parameters.GetProperty("query")).ToList();
        Assert.Equal(2, query.Count);
        Assert.Equal(100, query[0].GetProperty("limit").GetInt32());
        Assert.False(query[0].TryGetProperty("continuation_token", out _));
        Assert.Equal("c1", query[1].GetProperty("continuation_token").GetString());
        Assert.Equal(("takealot", Shop.Sid), (agent.Calls[0].Platform, agent.Calls[0].Sid));

        var first = batch.Orders.Single(order => order.OrderNumber == "9001");
        Assert.Equal("Takealot:4001:9001", first.ErpId);
        Assert.Equal("Shipped to Customer", first.Status);
        Assert.Equal("9001", Assert.Single(first.PlatformOrders).PoNumber);
        Assert.Equal(new OrderTimeValue("2026-11-20 10:00:00", "Takealot"), first.Times.Created);
        Assert.Equal(2, first.Lines.Count);
        Assert.Equal(("SKU-A", "1", "77", 2, 100m, "ZAR"),
            (first.Lines[0].SkuCode, first.Lines[0].SkuId, first.Lines[0].ProductId, first.Lines[0].Quantity, first.Lines[0].UnitPrice, first.Lines[0].Currency));
        Assert.Equal(230m, first.TotalAmount);
        Assert.Equal("ZAR", first.TotalCurrency);
        Assert.Contains("15", first.Details);
        Assert.Equal("Preparing for Customer", batch.Orders.Single(order => order.OrderNumber == "9002").Status);
    }

    [Fact]
    public async Task The_date_filter_uses_south_african_calendar_days_for_the_last_90_days()
    {
        var agent = new JsonScriptedAgent().Respond(Sales, Page("""{"items":[],"count":0,"limit":100}"""));

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        var query = agent.Calls.Single().Parameters.GetProperty("query");
        Assert.Equal("2026-08-29", query.GetProperty("order_date__gte").GetString());
        Assert.Equal("2026-11-27", query.GetProperty("order_date__lte").GetString());
        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
    }

    [Fact]
    public async Task A_repeated_continuation_token_stops_the_paging()
    {
        var page = Page("""{"items":[{"order_id":1,"order_item_id":1,"sku":"A","selling_price":1,"quantity":1}],"continuation_token":"same"}""");
        var agent = new JsonScriptedAgent().Respond(Sales, page, page);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(2, agent.Calls.Count);
        Assert.Single(batch.Orders);
    }

    [Fact]
    public async Task A_sale_without_a_valid_quantity_skips_its_order_and_a_cancelled_sale_is_disabled()
    {
        var agent = new JsonScriptedAgent().Respond(Sales, Page(
            """{"items":[{"order_id":1,"order_item_id":1,"sku":"A","selling_price":10,"quantity":"x"},{"order_id":2,"order_item_id":2,"sku":"B","selling_price":10,"sale_status":"Cancelled by Customer"}]}"""));

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(2, batch.Total);
        Assert.Equal(1, batch.SkipReasons["销售明细数量格式不正确"]);
        var order = Assert.Single(batch.Orders);
        // 缺数量时按一件计；已取消的明细标记为停用。
        Assert.Equal(1, order.Lines[0].Quantity);
        Assert.True(order.Lines[0].Disabled);
    }

    [Fact]
    public async Task A_platform_error_body_fails_the_read_with_its_message()
    {
        var agent = new JsonScriptedAgent().Respond(Sales, Page("""{"message":"order_date__gte is invalid"}"""));

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Contains("order_date__gte is invalid", error);
    }

    [Fact]
    public async Task An_unparsable_response_body_fails_the_read()
    {
        var agent = new JsonScriptedAgent().Respond(Sales, Page("not json"));

        Assert.Contains("响应格式不正确", OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task An_expired_platform_authorization_is_reported_to_the_user()
    {
        var agent = new JsonScriptedAgent().FailWith(AuthExpired);

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(AuthExpired, error);
    }
}
