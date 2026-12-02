using System.Text.Json;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

/// <summary>Lazada 与 Daraz 订单读取共用的场景；两个平台各有一个派生测试类，保证各自的平台名与代理平台正确。</summary>
public abstract class LazadaFamilyOrderSourceTests(string platformName, string agentPlatform)
{
    private const string List = "/orders/get";
    private const string Items = "/orders/items/get";
    private const string EmptyList = """{"code":"0","data":{"count":0,"countTotal":0,"orders":[]}}""";

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-27T00:00:00Z");

    private PlatformShopRef Shop => new(3001, platformName, "测试店铺");

    private protected abstract IPlatformOrderSource Create(IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time);

    private IPlatformOrderSource Source(ScriptedAgentByApi agent) => Create(agent, new TestErpTokenStore("test-token"), new ScriptedClock(Now));

    [Fact]
    public async Task The_source_uses_the_shop_platform_name_and_agent_platform()
    {
        var agent = new ScriptedAgentByApi().Otherwise(List, EmptyList);
        var source = Source(agent);

        OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(platformName, source.Platform);
        Assert.Equal(agentPlatform, Assert.Single(agent.Calls).Platform);
    }

    [Fact]
    public async Task Orders_are_paged_by_offset_and_items_are_merged_by_sku_into_snapshots()
    {
        // Given 列表共 101 单（第一页 100 条、第二页 1 条）；第 1 单有 3 个商品件（2 件同 SKU、1 件另一 SKU）。
        var firstPage = string.Join(',', Enumerable.Range(1, 100).Select(index =>
            index == 1 ? Order("9001", "9001", """["pending","ready_to_ship"]""") : Order((9000 + index).ToString(), (9000 + index).ToString(), """["pending"]""")));
        var agent = new ScriptedAgentByApi()
            .Respond(List,
                "{\"code\":\"0\",\"data\":{\"count\":100,\"countTotal\":101,\"orders\":[" + firstPage + "]}}",
                "{\"code\":\"0\",\"data\":{\"count\":1,\"countTotal\":101,\"orders\":[" + Order("9101", "9101", """["delivered"]""") + "]}}")
            .Respond(Items,
                "{\"code\":\"0\",\"data\":[" + Group("9001", """
                    {"order_item_id":1,"sku_id":"S1","sku":"SKU-A","shop_sku":"SKU-A_SG","name":"Toothbrush","variation":"Blue","paid_price":"9.50","item_price":"10.00","currency":"SGD","status":"pending","shipment_provider":"Standard Express","tracking_code":"TRK1","product_main_image":"https://img/a.jpg"},
                    {"order_item_id":2,"sku_id":"S1","sku":"SKU-A","shop_sku":"SKU-A_SG","name":"Toothbrush","variation":"Blue","paid_price":"9.50","item_price":"10.00","currency":"SGD","status":"ready_to_ship"},
                    {"order_item_id":3,"sku_id":"S2","sku":"SKU-B","name":"Cup","paid_price":"5.00","currency":"SGD","status":"pending"}
                    """) + "," + string.Join(',', Enumerable.Range(2, 49).Select(index => Group((9000 + index).ToString(), OneItem()))) + "]}",
                "{\"code\":\"0\",\"data\":[" + string.Join(',', Enumerable.Range(51, 50).Select(index => Group((9000 + index).ToString(), OneItem()))) + "]}",
                "{\"code\":\"0\",\"data\":[" + Group("9101", OneItem()) + "]}");
        var progress = new List<OrderReadProgress>();

        // When 读取店铺订单。
        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, progress.Add, TestContext.Current.CancellationToken));

        // Then 读取 101 单且全部转换。
        Assert.Equal(101, batch.Total);
        Assert.Equal(101, batch.Orders.Count);
        Assert.Empty(batch.SkipReasons);
        var order = batch.Orders[0];
        Assert.Equal($"{platformName}:3001:9001", order.ErpId);
        Assert.Equal("9001", order.OrderNumber);
        Assert.Equal(platformName, order.Platform);
        Assert.Equal("pending,ready_to_ship", order.Status);
        Assert.Equal(24.0m, order.TotalAmount);
        Assert.Equal("SGD", order.TotalCurrency);
        Assert.Equal("Ann Lee", order.Buyer);
        Assert.Equal("Standard Express", order.Logistics);
        Assert.Equal("9001", Assert.Single(order.PlatformOrders).PoNumber);
        Assert.Equal(2, order.Lines.Count);
        var line = order.Lines[0];
        Assert.Equal(("S1", "SKU-A", 2, "Toothbrush", "Blue", 9.5m, "SGD"),
            (line.SkuId, line.SkuCode, line.Quantity, line.Name, line.Specs, line.UnitPrice, line.Currency));
        Assert.Equal("https://img/a.jpg", line.ImageUrl);
        Assert.Contains("TRK1", line.Details);
        Assert.Contains("COD", order.Details);
        Assert.Equal(("SKU-B", 1), (order.Lines[1].SkuCode, order.Lines[1].Quantity));

        // 调用：列表按创建时间升序，用偏移翻页；商品明细每次最多 50 个订单号，用方括号包裹。
        var lists = agent.CallsTo(List).ToList();
        Assert.Equal(["0", "100"], lists.Select(call => call.Parameters["offset"]));
        Assert.All(lists, call =>
        {
            Assert.Equal("100", call.Parameters["limit"]);
            Assert.Equal("created_at", call.Parameters["sort_by"]);
            Assert.Equal("ASC", call.Parameters["sort_direction"]);
            Assert.Equal("2026-11-27T00:00:00+00:00", call.Parameters["created_before"]);
            Assert.Equal("2026-08-29T00:00:00+00:00", call.Parameters["created_after"]);
        });
        var itemCalls = agent.CallsTo(Items).ToList();
        Assert.Equal(3, itemCalls.Count); // 101 单 → 50 + 50 + 1
        Assert.StartsWith("[9001,9002,", itemCalls[0].Parameters["order_ids"]);
        Assert.EndsWith("]", itemCalls[0].Parameters["order_ids"]);
        Assert.Equal(50, itemCalls[0].Parameters["order_ids"].Trim('[', ']').Split(',').Length);
        Assert.Equal("[9101]", itemCalls[2].Parameters["order_ids"]);
        Assert.Equal("details", progress[^1].Stage);
    }

    [Fact]
    public async Task No_orders_returns_an_empty_batch_without_reading_items()
    {
        var agent = new ScriptedAgentByApi().Respond(List, EmptyList);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(agent.CallsTo(Items));
    }

    [Fact]
    public async Task Orders_without_number_or_items_are_skipped_with_reasons()
    {
        // Given 列表 3 单：缺订单号、没有商品明细、正常。
        var agent = new ScriptedAgentByApi()
            .Respond(List, "{\"code\":\"0\",\"data\":{\"count\":3,\"countTotal\":3,\"orders\":[{\"statuses\":[\"pending\"]}," +
                Order("9002", "9002", """["pending"]""") + "," + Order("9003", "9003", """["pending"]""") + "]}}")
            .Respond(Items, "{\"code\":\"0\",\"data\":[" + Group("9003", OneItem()) + "]}");

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 读取 3 单，只有 9003 成功。
        Assert.Equal(3, batch.Total);
        Assert.Equal(["9003"], batch.Orders.Select(order => order.OrderNumber));
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["详情缺少商品行"]);
    }

    [Fact]
    public async Task Times_are_normalized_to_an_iso_wall_time_with_an_offset()
    {
        // Given 平台时间形如 "2026-11-20 08:30:15 +0800"，另一单的时间无法识别。
        var agent = new ScriptedAgentByApi()
            .Respond(List, "{\"code\":\"0\",\"data\":{\"countTotal\":2,\"orders\":[" +
                Order("9001", "9001", """["pending"]""") + "," +
                Order("9002", "9002", """["pending"]""").Replace("2026-11-20 08:30:15 +0800", "yesterday") + "]}}")
            .Respond(Items, "{\"code\":\"0\",\"data\":[" + Group("9001", OneItem()) + "," + Group("9002", OneItem()) + "]}");

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 可识别的时间补冒号偏移；无法识别的不保存。
        Assert.Equal("2026-11-20T08:30:15+08:00", batch.Orders[0].Times.Created?.Raw);
        Assert.Null(batch.Orders[1].Times.Created);
    }

    [Theory]
    [InlineData("IllegalAccessToken")]
    [InlineData("InvalidToken")]
    public async Task An_invalid_access_token_tells_the_user_to_reauthorize_the_shop(string code)
    {
        var agent = new ScriptedAgentByApi().Respond(List, $$"""{"code":"{{code}}","type":"ISP","message":"The specified access token is invalid or expired","request_id":"r1"}""");

        var result = await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Equal("该店铺的平台授权已失效，请在旺销王重新授权后重试。", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task A_platform_error_in_the_list_or_items_fails_the_whole_read()
    {
        var listError = new ScriptedAgentByApi().Respond(List, """{"code":"ApiCallLimit","message":"Api call limit exceeded","type":"ISP"}""");
        Assert.Contains("Api call limit exceeded", OpResultAssert.Err(
            await Source(listError).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));

        var itemsError = new ScriptedAgentByApi()
            .Respond(List, "{\"code\":\"0\",\"data\":{\"countTotal\":1,\"orders\":[" + Order("9001", "9001", """["pending"]""") + "]}}")
            .Respond(Items, """{"code":"SystemBusy","message":"System is busy"}""");
        Assert.Contains("System is busy", OpResultAssert.Err(
            await Source(itemsError).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task A_response_without_data_or_a_failed_agent_call_fails_the_whole_read()
    {
        var noData = new ScriptedAgentByApi().Respond(List, """{"code":"0"}""");
        Assert.NotEmpty(OpResultAssert.Err(await Source(noData).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));

        var failed = new ScriptedAgentByApi().FailWith("ERP 平台接口请求超时，请重试。");
        Assert.Equal("ERP 平台接口请求超时，请重试。",
            OpResultAssert.Err(await Source(failed).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task The_platform_response_may_be_json_text()
    {
        var text = JsonSerializer.Serialize(EmptyList);
        var agent = new ScriptedAgentByApi().Respond(List, text);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
    }

    private static string Order(string id, string number, string statuses) =>
        "{\"order_id\":" + id + ",\"order_number\":\"" + number + "\",\"statuses\":" + statuses +
        ",\"created_at\":\"2026-11-20 08:30:15 +0800\",\"updated_at\":\"2026-11-21 09:00:00 +0800\",\"price\":\"24.00\"," +
        "\"shipping_fee\":\"2.00\",\"payment_method\":\"COD\",\"buyer_note\":\"call me\",\"items_count\":3," +
        "\"address_shipping\":{\"first_name\":\"Ann\",\"last_name\":\"Lee\",\"city\":\"Singapore\",\"country\":\"SG\"}}";

    private static string Group(string id, string items) =>
        "{\"order_id\":" + id + ",\"order_number\":" + id + ",\"order_items\":[" + items + "]}";

    private static string OneItem() =>
        "{\"order_item_id\":1,\"sku_id\":\"S9\",\"sku\":\"SKU-Z\",\"name\":\"Pen\",\"paid_price\":\"3.00\",\"currency\":\"SGD\",\"status\":\"pending\"}";
}
