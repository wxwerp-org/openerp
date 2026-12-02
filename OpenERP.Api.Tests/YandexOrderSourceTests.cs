using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class YandexOrderSourceTests
{
    private const string Campaigns = "getCampaigns";
    private const string Orders = "getOrders";
    private const string AuthExpired = "该店铺的平台授权已失效，请在旺销王重新授权后重试。";
    private const string Empty = """{"orders":[],"pager":{"total":0,"currentPage":1,"pagesCount":0}}""";
    private static readonly PlatformShopRef Shop = new(5001, YandexOrderSource.PlatformName, "Yandex 测试店");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-27T10:00:00Z");

    private static YandexOrderSource Source(JsonScriptedAgent agent) =>
        new(agent, new TestErpTokenStore("test-token"), new ScriptedClock(Now));

    // 旺销王把 Yandex 的响应正文作为 JSON 文本放在 content 里。
    private static string Page(string json) => JsonScriptedAgent.Embedded(json);

    private static string[] EmptyWindows(int count) => [.. Enumerable.Repeat(Page(Empty), count)];

    private static string Wrap(string orders, int pages) =>
        "{\"orders\":[" + orders + "],\"pager\":{\"pagesCount\":" + pages + "}}";

    private const string OrderA =
        """{"id":7001,"status":"PROCESSING","substatus":"STARTED","creationDate":"20-11-2026 14:05:09","currency":"RUR","itemsTotal":300,"deliveryTotal":50,"paymentType":"PREPAID","paymentMethod":"YANDEX","buyer":{"lastName":"Ivanov","firstName":"Ivan"},"items":[{"id":11,"offerId":"SKU-A","offerName":"Lamp","price":100,"count":2},{"id":12,"shopSku":"SKU-B","price":100,"count":1}],"delivery":{"serviceName":"Courier","dispatchType":"BUYER","region":{"name":"Moscow"},"address":{"country":"Russia"},"shipments":[{"shipmentDate":"22-11-2026"}],"tracks":[{"trackCode":"TR1"}]}}""";

    [Fact]
    public async Task Orders_of_every_campaign_are_read_by_window_and_page_and_mapped_to_snapshots()
    {
        // Given 两个 campaign；第一个 campaign 的最近窗口有两页订单，其余窗口为空，第二个 campaign 全空。
        var agent = new JsonScriptedAgent()
            .Respond(Campaigns, Page("""{"campaigns":[{"id":111,"business":{"id":1}},{"id":222}],"pager":{"pagesCount":1}}"""))
            .Respond(Orders,
                Page(Wrap(OrderA + ",{\"status\":\"DELIVERED\"}", 2)),
                Page("""{"orders":[{"id":7002,"status":"DELIVERED","creationDate":"21-11-2026 01:00:00","currency":"RUR","items":[{"id":21,"offerId":"SKU-C","buyerPrice":40,"count":3}]}],"pager":{"pagesCount":2,"currentPage":2}}"""))
            .Respond(Orders, [.. EmptyWindows(2), .. EmptyWindows(3)]);

        // When 读取店铺订单。
        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 逐 campaign、逐 30 天窗口、逐页读取，缺订单号的记录被跳过，其余映射为统一快照。
        Assert.Equal(3, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        var calls = agent.CallsTo(Orders).ToList();
        Assert.Equal(7, calls.Count);
        Assert.All(agent.Calls, call => Assert.Equal(("yandex", Shop.Sid), (call.Platform, call.Sid)));
        Assert.Equal("111", calls[0].Parameters.GetProperty("path").GetProperty("campaignId").ToString());
        Assert.Equal("222", calls[^1].Parameters.GetProperty("path").GetProperty("campaignId").ToString());
        var firstQuery = calls[0].Parameters.GetProperty("query");
        Assert.Equal("29-10-2026", firstQuery.GetProperty("fromDate").GetString());
        Assert.Equal("27-11-2026", firstQuery.GetProperty("toDate").GetString());
        Assert.Equal(1, firstQuery.GetProperty("page").GetInt32());
        Assert.Equal(2, calls[1].Parameters.GetProperty("query").GetProperty("page").GetInt32());
        Assert.Equal("29-09-2026", calls[2].Parameters.GetProperty("query").GetProperty("fromDate").GetString());
        Assert.Equal("28-10-2026", calls[2].Parameters.GetProperty("query").GetProperty("toDate").GetString());

        var first = batch.Orders[0];
        Assert.Equal("Yandex:5001:7001", first.ErpId);
        Assert.Equal("7001", first.OrderNumber);
        Assert.Equal("PROCESSING", first.Status);
        Assert.Equal("STARTED", Assert.Single(first.PlatformOrders).StatusText);
        Assert.Equal(new OrderTimeValue("20-11-2026 14:05:09", "Yandex"), first.Times.Created);
        Assert.Equal("Ivanov Ivan", first.Buyer);
        Assert.Equal("Courier", first.Logistics);
        Assert.Equal(350m, first.TotalAmount);
        Assert.Equal("RUR", first.TotalCurrency);
        Assert.Equal(("SKU-A", "11", "Lamp", 2, 100m), (first.Lines[0].SkuCode, first.Lines[0].SkuId, first.Lines[0].Name, first.Lines[0].Quantity, first.Lines[0].UnitPrice));
        Assert.Equal("SKU-B", first.Lines[1].SkuCode);
        Assert.Contains("TR1", first.Details);
        Assert.Contains("Moscow", first.Details);
        // 没有 itemsTotal 时按商品行合计，单价缺失时退回买家价。
        Assert.Equal(120m, batch.Orders[1].TotalAmount);
    }

    [Fact]
    public async Task Campaigns_are_read_across_pages()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Campaigns,
                Page("""{"campaigns":[{"id":1}],"pager":{"pagesCount":2}}"""),
                Page("""{"campaigns":[{"id":2}],"pager":{"pagesCount":2}}"""))
            .Respond(Orders, EmptyWindows(6));

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
        Assert.Equal(2, agent.CallsTo(Campaigns).Last().Parameters.GetProperty("query").GetProperty("page").GetInt32());
        Assert.Equal(6, agent.CallsTo(Orders).Count());
    }

    [Fact]
    public async Task An_account_without_campaigns_has_no_orders_and_makes_no_order_calls()
    {
        var agent = new JsonScriptedAgent().Respond(Campaigns, Page("""{"campaigns":[],"pager":{"pagesCount":0}}"""));

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(agent.CallsTo(Orders));
    }

    [Fact]
    public async Task Order_creation_time_keeps_the_source_value_and_sorts_as_a_date()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Campaigns, Page("""{"campaigns":[{"id":1}]}"""))
            .Respond(Orders, Page(Wrap(OrderA, 1)), Page(Empty), Page(Empty));

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        var created = batch.Orders.Single().Times.Created!;
        Assert.Equal("20-11-2026 14:05:09", created.Raw);
        Assert.Equal(new DateTime(2026, 11, 20, 14, 5, 9).Ticks, OrderSourceTime.ToTicks(created.Raw));
    }

    [Fact]
    public async Task An_order_without_items_or_with_a_bad_quantity_is_skipped_with_its_reason()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Campaigns, Page("""{"campaigns":[{"id":1}]}"""))
            .Respond(Orders,
                Page("""{"orders":[{"id":1,"status":"PROCESSING"},{"id":2,"items":[{"offerId":"A","count":"x"}]}],"pager":{"pagesCount":1}}"""),
                Page(Empty), Page(Empty));

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(2, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);
        Assert.Equal(1, batch.SkipReasons["商品数量格式不正确"]);
    }

    [Fact]
    public async Task A_platform_error_body_fails_the_read_with_its_message()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Campaigns, Page("""{"campaigns":[{"id":1}]}"""))
            .Respond(Orders, Page("""{"status":"ERROR","errors":[{"code":"BAD_REQUEST","message":"Invalid date range"}]}"""));

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Contains("Invalid date range", error);
    }

    [Theory]
    [InlineData(Campaigns)]
    [InlineData(Orders)]
    public async Task An_expired_platform_authorization_is_reported_to_the_user(string failingApi)
    {
        var agent = new JsonScriptedAgent()
            .Respond(Campaigns, Page("""{"campaigns":[{"id":1}]}"""))
            .FailApi(failingApi, AuthExpired);

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(AuthExpired, error);
    }
}
