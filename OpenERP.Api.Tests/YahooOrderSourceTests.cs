using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class YahooOrderSourceTests
{
    private const string List = "/ShoppingWebService/V1/orderList";
    private const string Info = "/ShoppingWebService/V1/orderInfo";
    private const string AuthExpired = "该店铺的平台授权已失效，请在旺销王重新授权后重试。";
    private static readonly PlatformShopRef Shop = new(6001, YahooOrderSource.PlatformName, "Yahoo 测试店");
    // 协调世界时 2026-11-26 20:00 在日本（UTC+9）是 11-27 05:00。
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-26T20:00:00Z");

    private static YahooOrderSource Source(JsonScriptedAgent agent) =>
        new(agent, new TestErpTokenStore("test-token"), new ScriptedClock(Now));

    // 旺销王把 Yahoo 的 XML 响应转成 JSON：单个子节点是对象，多个才是数组。
    private static string ListOf(int total, params string[] ids)
    {
        var rows = string.Join(",", ids.Select((id, index) => "{\"Index\":" + (index + 1) + ",\"OrderId\":\"" + id + "\"}"));
        return "{\"Result\":{\"Status\":\"OK\",\"Search\":{\"TotalCount\":" + total + ",\"OrderInfo\":[" + rows + "]}}}";
    }

    private const string InfoOfTwoLines =
        """{"Result":{"Status":"OK","OrderInfo":{"OrderId":"shop-1","OrderTime":"2026-11-20T10:00:00+09:00","OrderStatus":2,"TotalPrice":3500,"Pay":{"PayStatus":1,"PayMethod":"credit_card"},"Ship":{"ShipStatus":1,"ShipMethod":"yamato","ShipCharge":500,"ShipFirstName":"Taro","ShipLastName":"Yamada","ShipPrefecture":"Tokyo"},"Item":[{"LineId":1,"ItemId":"i1","Title":"Cup","SubCode":"S1","UnitPrice":1000,"Quantity":3},{"LineId":2,"ItemId":"i2","Title":"Plate","UnitPrice":0,"Quantity":1}]}}}""";

    private const string InfoOfOneLine =
        """{"Result":{"Status":"OK","OrderInfo":{"OrderId":"shop-2","OrderTime":"2026-11-21 08:00:00","OrderStatus":5,"Item":{"LineId":1,"ItemId":"i3","Title":"Bowl","UnitPrice":800,"Quantity":2}}}}""";

    [Fact]
    public async Task Orders_are_listed_then_read_in_detail_and_mapped_to_snapshots()
    {
        // Given 列表有三个订单号（其中一条没有订单号），详情里一个有两行商品、一个只有一行（XML 转 JSON 后是对象）。
        var agent = new JsonScriptedAgent()
            .Respond(List, """{"Result":{"Status":"OK","Search":{"TotalCount":3,"OrderInfo":[{"Index":1,"OrderId":"shop-1"},{"Index":2,"OrderId":"shop-2"},{"Index":3}]}}}""")
            .Respond(Info, InfoOfTwoLines, InfoOfOneLine);

        // When 读取店铺订单。
        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 缺订单号的记录被跳过，其余按详情映射为统一快照。
        Assert.Equal(3, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.All(agent.Calls, call => Assert.Equal(("yahoo", Shop.Sid, "post"), (call.Platform, call.Sid, call.Method)));
        var target = agent.CallsTo(Info).First().Parameters.GetProperty("Target");
        Assert.Equal("shop-1", target.GetProperty("OrderId").GetString());
        Assert.Contains("Quantity", target.GetProperty("Field").GetString());

        var first = batch.Orders[0];
        Assert.Equal("Yahoo:6001:shop-1", first.ErpId);
        Assert.Equal("shop-1", first.OrderNumber);
        Assert.Equal("2", first.Status);
        Assert.Equal(new OrderTimeValue("2026-11-20T10:00:00+09:00", "Yahoo"), first.Times.Created);
        Assert.Equal("Yamada Taro", first.Buyer);
        Assert.Equal("yamato", first.Logistics);
        Assert.Equal(3500m, first.TotalAmount);
        Assert.Equal("JPY", first.TotalCurrency);
        Assert.Equal(2, first.Lines.Count);
        Assert.Equal(("S1", "1", "Cup", 3, 1000m), (first.Lines[0].SkuCode, first.Lines[0].SkuId, first.Lines[0].Name, first.Lines[0].Quantity, first.Lines[0].UnitPrice));
        Assert.Equal("i2", first.Lines[1].SkuCode);
        Assert.Contains("credit_card", first.Details);
        Assert.Contains("Tokyo", first.Details);

        // 没有 TotalPrice 时按商品行合计。
        var second = batch.Orders[1];
        Assert.Equal("Bowl", Assert.Single(second.Lines).Name);
        Assert.Equal(1600m, second.TotalAmount);
    }

    [Fact]
    public async Task The_search_window_is_the_last_90_days_in_japan_time()
    {
        var agent = new JsonScriptedAgent().Respond(List, """{"Result":{"Status":"OK","Search":{"TotalCount":0}}}""");

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        var search = agent.CallsTo(List).Single().Parameters.GetProperty("Search");
        Assert.Equal("20261127050000", search.GetProperty("Condition").GetProperty("OrderTimeTo").GetString());
        Assert.Equal("20260829050000", search.GetProperty("Condition").GetProperty("OrderTimeFrom").GetString());
        Assert.Equal(1, search.GetProperty("Start").GetInt32());
        Assert.Equal(0, batch.Total);
        Assert.Empty(agent.CallsTo(Info));
    }

    [Fact]
    public async Task A_full_page_is_followed_by_the_next_start_position()
    {
        // Given 总数 501：第一页 500 个订单号，第二页 1 个。
        var firstPage = ListOf(501, [.. Enumerable.Range(1, 500).Select(n => $"o{n}")]);
        var agent = new JsonScriptedAgent()
            .Respond(List, firstPage, ListOf(501, "o501"))
            .Respond(Info, [.. Enumerable.Repeat(InfoOfOneLine, 501)]);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(501, batch.Total);
        Assert.Equal(501, batch.Orders.Count);
        Assert.Equal(501, batch.Orders.Select(order => order.ErpId).Distinct().Count());
        var starts = agent.CallsTo(List).Select(call => call.Parameters.GetProperty("Search").GetProperty("Start").GetInt32()).ToList();
        Assert.Equal([1, 501], starts);
    }

    [Fact]
    public async Task A_single_order_in_the_list_is_read_even_though_it_is_not_an_array()
    {
        var agent = new JsonScriptedAgent()
            .Respond(List, """{"Result":{"Status":"OK","Search":{"TotalCount":1,"OrderInfo":{"Index":1,"OrderId":"shop-2"}}}}""")
            .Respond(Info, InfoOfOneLine);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal("shop-2", Assert.Single(batch.Orders).OrderNumber);
    }

    [Fact]
    public async Task Order_creation_time_keeps_the_source_value_and_sorts_as_a_date()
    {
        var agent = new JsonScriptedAgent()
            .Respond(List, ListOf(2, "shop-1", "shop-2"))
            .Respond(Info, InfoOfTwoLines, InfoOfOneLine);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(new DateTime(2026, 11, 20, 10, 0, 0).Ticks, OrderSourceTime.ToTicks(batch.Orders[0].Times.Created!.Raw));
        Assert.Equal(new DateTime(2026, 11, 21, 8, 0, 0).Ticks, OrderSourceTime.ToTicks(batch.Orders[1].Times.Created!.Raw));
    }

    [Fact]
    public async Task An_order_without_item_lines_or_with_a_bad_quantity_is_skipped_with_its_reason()
    {
        var agent = new JsonScriptedAgent()
            .Respond(List, ListOf(2, "a", "b"))
            .Respond(Info,
                """{"Result":{"Status":"OK","OrderInfo":{"OrderId":"a","OrderStatus":2}}}""",
                """{"Result":{"Status":"OK","OrderInfo":{"OrderId":"b","Item":{"ItemId":"i","Quantity":"many"}}}}""");

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(2, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Equal(1, batch.SkipReasons["详情缺少商品行"]);
        Assert.Equal(1, batch.SkipReasons["商品数量格式不正确"]);
    }

    [Theory]
    [InlineData(List, """{"Result":{"Status":"NG","Error":{"Code":"pf-0001","Message":"invalid OrderTimeFrom"}}}""", "invalid OrderTimeFrom")]
    [InlineData(List, """{"Error":{"Code":"pf-9999","Message":"access denied"}}""", "access denied")]
    [InlineData(Info, """{"Result":{"Status":"NG","Error":{"Code":"pf-0002","Message":"order not found"}}}""", "order not found")]
    public async Task A_platform_error_in_the_response_fails_the_read_with_its_message(string api, string response, string expected)
    {
        var agent = new JsonScriptedAgent();
        agent.Respond(List, api == List ? response : ListOf(1, "shop-1"));
        if (api == Info)
            agent.Respond(Info, response);

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Contains(expected, error);
    }

    [Theory]
    [InlineData(List)]
    [InlineData(Info)]
    public async Task An_expired_platform_authorization_is_reported_to_the_user(string failingApi)
    {
        var agent = new JsonScriptedAgent().Respond(List, ListOf(1, "shop-1")).FailApi(failingApi, AuthExpired);

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(AuthExpired, error);
    }
}
