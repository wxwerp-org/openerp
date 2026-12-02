using System.Text.Json;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class ShopeeOrderSourceTests
{
    private const string List = "/order/get_order_list";
    private const string Detail = "/order/get_order_detail";
    private const string EmptyList = """{"error":"","message":"","response":{"more":false,"order_list":[]}}""";

    private static readonly PlatformShopRef Shop = new(2001, ShopeeOrderSource.PlatformName, "测试店铺");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-27T00:00:00Z");

    private static ShopeeOrderSource Source(ScriptedAgentByApi agent) =>
        new(agent, new TestErpTokenStore("test-token"), new ScriptedClock(Now));

    [Fact]
    public async Task Orders_are_listed_in_15_day_windows_with_cursor_then_read_in_detail_and_mapped()
    {
        // Given 第一个 15 天窗口有两页订单号（第一页 more=true 带游标），其余窗口为空；详情含两件不同 SKU 和一件无价格商品。
        var agent = new ScriptedAgentByApi()
            .Respond(List,
                """{"error":"","response":{"more":true,"next_cursor":"c1","order_list":[{"order_sn":"2611A","order_status":"READY_TO_SHIP"}]}}""",
                """{"error":"","response":{"more":false,"order_list":[{"order_sn":"2611B","order_status":"COMPLETED"}]}}""")
            .Otherwise(List, EmptyList)
            .Respond(Detail, """
                {"error":"","message":"","response":{"order_list":[
                  {"order_sn":"2611A","region":"SG","currency":"SGD","cod":true,"total_amount":25.5,"order_status":"READY_TO_SHIP",
                   "payment_method":"Credit Card","message_to_seller":"hi","buyer_username":"buyer1","shipping_carrier":"SPX Express",
                   "create_time":1795000000,"pay_time":1795000100,"pickup_done_time":0,"ship_by_date":1795086400,
                   "recipient_address":{"name":"Receiver A"},"package_list":[{"package_number":"PK1"}],
                   "item_list":[
                     {"item_id":11,"order_item_id":111,"item_name":"Toothbrush","item_sku":"PARENT","model_id":1101,"model_sku":"SKU-A","model_name":"Blue",
                      "model_quantity_purchased":2,"model_original_price":10.0,"model_discounted_price":9.5,"image_info":{"image_url":"https://img/a.jpg"}},
                     {"item_id":12,"model_id":1201,"item_sku":"SKU-B","item_name":"Cup","model_quantity_purchased":1,"model_original_price":6.5}]},
                  {"order_sn":"2611B","currency":"SGD","order_status":"COMPLETED","create_time":1794900000000,
                   "item_list":[{"item_id":13,"item_name":"Pen","model_quantity_purchased":3}]}]}}
                """);
        var progress = new List<OrderReadProgress>();

        // When 读取店铺订单。
        var result = await Source(agent).ReadOrdersAsync(Shop, progress.Add, TestContext.Current.CancellationToken);

        // Then 读取 2 单并映射为统一快照。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(2, batch.Total);
        Assert.Empty(batch.SkipReasons);
        var first = batch.Orders[0];
        Assert.Equal("Shopee:2001:2611A", first.ErpId);
        Assert.Equal("2611A", first.OrderNumber);
        Assert.Equal("Shopee", first.Platform);
        Assert.Equal("READY_TO_SHIP", first.Status);
        Assert.Equal(25.5m, first.TotalAmount);
        Assert.Equal("SGD", first.TotalCurrency);
        Assert.Equal("buyer1", first.Buyer);
        Assert.Equal("SPX Express", first.Logistics);
        Assert.Equal("1795000000", first.Times.Created?.Raw);
        Assert.Equal("1795000100", first.Times.Paid?.Raw);
        Assert.Null(first.Times.Dispatched);
        Assert.Equal("2611A", Assert.Single(first.PlatformOrders).PoNumber);
        Assert.Equal(2, first.Lines.Count);
        var line = first.Lines[0];
        Assert.Equal(("11", "111", "1101", "SKU-A", 2), (line.ProductId, line.Oguid, line.SkuId, line.SkuCode, line.Quantity));
        Assert.Equal(("Toothbrush", "Blue", 9.5m, "SGD"), (line.Name, line.Specs, line.UnitPrice, line.Currency));
        Assert.Equal("https://img/a.jpg", line.ImageUrl);
        Assert.Equal(("SKU-B", 6.5m), (first.Lines[1].SkuCode, first.Lines[1].UnitPrice));
        Assert.Contains("Receiver A", first.Details);
        Assert.Contains("PK1", first.Details);
        // 13 位毫秒时间戳换算成 10 位秒。
        Assert.Equal("1794900000", batch.Orders[1].Times.Created?.Raw);

        // 调用：全部使用 GET，按创建时间分段，第二页带上一页返回的游标。
        Assert.All(agent.Calls, call =>
        {
            Assert.Equal("shopee", call.Platform);
            Assert.Equal(2001, call.Sid);
            Assert.Equal("GET", call.Method);
        });
        var lists = agent.CallsTo(List).ToList();
        Assert.Equal(7, lists.Count); // 90 天 / 15 天 = 6 个窗口，第一个窗口多一页。
        Assert.False(lists[0].Parameters.ContainsKey("cursor"));
        Assert.Equal("c1", lists[1].Parameters["cursor"]);
        Assert.All(lists, call =>
        {
            Assert.Equal("create_time", call.Parameters["time_range_field"]);
            Assert.Equal("100", call.Parameters["page_size"]);
            Assert.InRange(long.Parse(call.Parameters["time_to"]) - long.Parse(call.Parameters["time_from"]), 0, 15 * 86400);
        });
        Assert.Equal((Now.ToUnixTimeSeconds() - 1).ToString(), lists[^1].Parameters["time_to"]);
        Assert.Equal((Now.ToUnixTimeSeconds() - 90 * 86400).ToString(), lists[0].Parameters["time_from"]);
        var detail = Assert.Single(agent.CallsTo(Detail));
        Assert.Equal("2611A,2611B", detail.Parameters["order_sn_list"]);
        Assert.Contains("item_list", detail.Parameters["response_optional_fields"]);
        Assert.Equal("details", progress[^1].Stage);
        Assert.Equal(2, progress[^1].Processed);
    }

    [Fact]
    public async Task No_orders_returns_an_empty_batch_without_reading_details()
    {
        // Given 所有窗口都没有订单。
        var agent = new ScriptedAgentByApi().Otherwise(List, EmptyList);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 读取 0 单，不调用详情。
        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(agent.CallsTo(Detail));
    }

    [Fact]
    public async Task Details_are_requested_in_batches_of_50_order_numbers()
    {
        // Given 一页列出 120 个订单号，详情逐批返回对应订单。
        var rows = string.Join(',', Enumerable.Range(0, 120).Select(index => "{\"order_sn\":\"SN" + index.ToString("D3") + "\"}"));
        var agent = new ScriptedAgentByApi()
            .Respond(List, "{\"error\":\"\",\"response\":{\"more\":false,\"order_list\":[" + rows + "]}}")
            .Otherwise(List, EmptyList);
        foreach (var chunk in Enumerable.Range(0, 120).Chunk(50))
        {
            var details = string.Join(',', chunk.Select(index =>
                "{\"order_sn\":\"SN" + index.ToString("D3") + "\",\"order_status\":\"COMPLETED\",\"item_list\":[{\"item_id\":1,\"model_quantity_purchased\":1}]}"));
            agent.Respond(Detail, "{\"error\":\"\",\"response\":{\"order_list\":[" + details + "]}}");
        }

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 分 3 批（50、50、20）读取，全部转换成功。
        Assert.Equal(120, batch.Total);
        Assert.Equal(120, batch.Orders.Count);
        Assert.Equal([50, 50, 20], agent.CallsTo(Detail).Select(call => call.Parameters["order_sn_list"].Split(',').Length));
    }

    [Fact]
    public async Task Orders_without_items_or_quantity_or_detail_are_skipped_with_reasons()
    {
        // Given 列出 4 个订单号：1 正常；2 没有商品行；3 商品数量缺失；4 详情里没有返回。
        var agent = new ScriptedAgentByApi()
            .Respond(List, """{"error":"","response":{"more":false,"order_list":[{"order_sn":"O1"},{"order_sn":"O2"},{"order_sn":"O3"},{"order_sn":"O4"},{"item_list":[]}]}}""")
            .Otherwise(List, EmptyList)
            .Respond(Detail, """
                {"error":"","response":{"order_list":[
                  {"order_sn":"O1","item_list":[{"item_id":1,"model_quantity_purchased":1}]},
                  {"order_sn":"O2","item_list":[]},
                  {"order_sn":"O3","item_list":[{"item_id":1}]}]}}
                """);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 读取 4 单（缺订单号的列表行不计入），只有第 1 单成功，其余按原因计入跳过。
        Assert.Equal(4, batch.Total);
        Assert.Equal(["O1"], batch.Orders.Select(order => order.OrderNumber));
        Assert.Equal(1, batch.SkipReasons["详情缺少商品行"]);
        Assert.Equal(1, batch.SkipReasons["商品数量格式不正确"]);
        Assert.Equal(1, batch.SkipReasons["详情缺少该订单"]);
    }

    [Fact]
    public async Task A_platform_error_fails_the_whole_read_with_its_message()
    {
        var agent = new ScriptedAgentByApi().Respond(List,
            """{"error":"error_param","message":"Wrong parameters, detail: time range exceeds 15 days","request_id":"r1"}""");

        var result = await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Contains("time range exceeds 15 days", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task An_invalid_access_token_tells_the_user_to_reauthorize_the_shop()
    {
        var agent = new ScriptedAgentByApi().Respond(List,
            """{"error":"error_auth","message":"Invalid access_token, please re-authorize.","request_id":"r1"}""");

        var result = await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Equal("该店铺的平台授权已失效，请在旺销王重新授权后重试。", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task A_detail_error_fails_the_whole_read()
    {
        var agent = new ScriptedAgentByApi()
            .Respond(List, """{"error":"","response":{"more":false,"order_list":[{"order_sn":"O1"}]}}""")
            .Otherwise(List, EmptyList)
            .Respond(Detail, """{"error":"error_server","message":"System busy"}""");

        var result = await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Contains("System busy", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task The_platform_response_may_be_json_text_and_a_failed_agent_call_fails_the_read()
    {
        // Given 平台响应以 JSON 文本形式放在 content 里。
        var text = JsonSerializer.Serialize("""{"error":"","response":{"more":false,"order_list":[]}}""");
        var batch = OpResultAssert.Ok(await Source(new ScriptedAgentByApi().Otherwise(List, text))
            .ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, batch.Total);

        // 旺销王调用失败（如超时）直接作为错误返回。
        var failed = await Source(new ScriptedAgentByApi().FailWith("ERP 平台接口请求超时，请重试。"))
            .ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("ERP 平台接口请求超时，请重试。", OpResultAssert.Err(failed));
    }

    [Fact]
    public async Task A_missing_next_cursor_stops_paging_instead_of_looping()
    {
        // Given 平台声称还有下一页（more=true）却没有给出游标。
        var agent = new ScriptedAgentByApi()
            .Respond(List, """{"error":"","response":{"more":true,"order_list":[]}}""")
            .Otherwise(List, EmptyList);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 不再对该窗口翻页：6 个窗口各一次调用。
        Assert.Equal(0, batch.Total);
        Assert.Equal(6, agent.CallsTo(List).Count());
    }
}
