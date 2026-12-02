using System.Globalization;
using System.Text.Json;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class NoonOrderSourceTests
{
    private const string Warehouses = "/warehouse-platform/v1/warehouses/list";
    private const string Orders = "/fbpi/v1/fbpi-orders/list";
    private const string AuthExpired = "该店铺的平台授权已失效，请在旺销王重新授权后重试。";
    private static readonly PlatformShopRef Shop = new(3001, NoonOrderSource.PlatformName, "Noon 测试店");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-27T00:00:00Z");

    private static NoonOrderSource Source(JsonScriptedAgent agent) =>
        new(agent, new TestErpTokenStore("test-token"), new ScriptedClock(Now));

    private const string OrderA =
        """{"fbpi_order_nr":"F100","mp_order_nr":"N100","mp_code":"noon","mp_country_code":"ae","customer_country_code":"sa","merchant_code":"STR1","currency_code":"AED","warehouse_code":"W1","order_created_at":"2026-11-20T08:30:00Z","items":[{"mp_item_nr":"N100-1","partner_sku":"SKU-A","mp_status":"MP_ITEM_STATUS_CONFIRMED","integration_status":"INTEGRATION_ITEM_STATUS_ACKNOWLEDGED","delivered_invoice_price":10.5,"estimated_shipping_date":"2026-11-22"},{"mp_item_nr":"N100-2","partner_sku":"SKU-B","mp_status":"MP_ITEM_STATUS_CANCELLED","integration_status":"INTEGRATION_ITEM_STATUS_OUT_OF_STOCK","delivered_invoice_price":99,"cancellation_reason_code":"OOS"}]}""";

    [Fact]
    public async Task Orders_are_read_per_warehouse_with_the_cursor_and_mapped_to_snapshots()
    {
        // Given 两个仓库：W1 有两页订单（第二页之后游标虽非空但订单为空），W2 没有订单。
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses, """{"next_token":"","warehouses":[{"warehouse_code":"W1","is_active":true},{"warehouse_code":"W2","is_active":false}]}""")
            .Respond(Orders,
                $$"""{"next_token":"t1","orders":[{{OrderA}},{"mp_order_nr":"no-fbpi","items":[]}]}""",
                """{"next_token":"t2","orders":[{"fbpi_order_nr":"F101","mp_order_nr":"N101","currency_code":"AED","warehouse_code":"W1","order_created_at":"2026-11-21T00:00:00Z","items":[{"mp_item_nr":"N101-1","partner_sku":"SKU-C","mp_status":"MP_ITEM_STATUS_CONFIRMED","integration_status":"INTEGRATION_ITEM_STATUS_SHIPPED","delivered_invoice_price":20}]}]}""",
                """{"next_token":"t3","orders":[]}""",
                """{"next_token":"w2","orders":[]}""");

        // When 读取店铺订单。
        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 逐仓库翻页，缺订单号的记录被跳过，其余映射为统一快照。
        Assert.Equal(3, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.All(agent.Calls, call => Assert.Equal(("noon", Shop.Sid, "post"), (call.Platform, call.Sid, call.Method)));
        var list = agent.CallsTo(Orders).ToList();
        Assert.Equal(["W1", "W1", "W1", "W2"], list.Select(call => call.Parameters.GetProperty("warehouse_code").GetString()));
        Assert.False(list[0].Query!.Value.TryGetProperty("next_token", out _));
        Assert.Equal("t1", list[1].Query!.Value.GetProperty("next_token").GetString());
        Assert.Equal("t2", list[2].Query!.Value.GetProperty("next_token").GetString());
        Assert.False(list[3].Query!.Value.TryGetProperty("next_token", out _));
        Assert.Equal(50, list[0].Parameters.GetProperty("limit").GetInt32());

        var first = batch.Orders[0];
        Assert.Equal("Noon:3001:F100", first.ErpId);
        Assert.Equal("N100", first.OrderNumber);
        Assert.Equal("ACKNOWLEDGED,CANCELLED", first.Status);
        Assert.Equal("F100", Assert.Single(first.PlatformOrders).PoNumber);
        Assert.Equal(new OrderTimeValue("2026-11-20T08:30:00Z", "Noon"), first.Times.Created);
        // 已取消的商品行不计入订单金额。
        Assert.Equal(10.5m, first.TotalAmount);
        Assert.Equal("AED", first.TotalCurrency);
        Assert.Equal(2, first.Lines.Count);
        Assert.Equal(("SKU-A", "N100-1", 1, 10.5m, false), (first.Lines[0].SkuCode, first.Lines[0].SkuId, first.Lines[0].Quantity, first.Lines[0].UnitPrice, first.Lines[0].Disabled ?? false));
        Assert.True(first.Lines[1].Disabled);
        Assert.Contains("\"站点国家\"", first.Details);
        Assert.Contains("OOS", first.Details);
        Assert.Equal("SHIPPED", batch.Orders[1].Status);
    }

    [Fact]
    public async Task The_time_window_covers_the_last_90_days_in_utc_iso_format()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses, """{"next_token":"","warehouses":[{"warehouse_code":"W1"}]}""")
            .Respond(Orders, """{"next_token":"x","orders":[]}""");

        OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        var parameters = agent.CallsTo(Orders).Single().Parameters;
        Assert.Equal("2026-08-29T00:00:00Z", parameters.GetProperty("created_after").GetString());
        Assert.Equal("2026-11-27T00:00:00Z", parameters.GetProperty("created_before").GetString());
    }

    [Fact]
    public async Task Order_creation_time_keeps_the_source_value_and_sorts_as_a_date()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses, """{"warehouses":[{"warehouse_code":"W1"}]}""")
            .Respond(Orders, $$"""{"next_token":"","orders":[{{OrderA}}]}""");

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        var created = batch.Orders.Single().Times.Created!;
        Assert.Equal("2026-11-20T08:30:00Z", created.Raw);
        Assert.Equal(new DateTime(2026, 11, 20, 8, 30, 0).Ticks, OrderSourceTime.ToTicks(created.Raw));
    }

    [Fact]
    public async Task Warehouses_are_read_across_pages_and_an_account_without_warehouses_has_no_orders()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses,
                """{"next_token":"p2","warehouses":[{"warehouse_code":"W1"}]}""",
                """{"next_token":"","warehouses":[{"warehouse_code":"W2"}]}""")
            .Respond(Orders, """{"next_token":"","orders":[]}""", """{"next_token":"","orders":[]}""");

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Equal("p2", agent.CallsTo(Warehouses).Last().Parameters.GetProperty("next_token").GetString());
        Assert.Equal(2, agent.CallsTo(Orders).Count());

        var none = new JsonScriptedAgent().Respond(Warehouses, """{"next_token":"","warehouses":[]}""");
        var empty = OpResultAssert.Ok(await Source(none).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, empty.Total);
        Assert.Empty(none.CallsTo(Orders));
    }

    [Fact]
    public async Task A_repeated_cursor_stops_the_paging_instead_of_looping()
    {
        var page = $$"""{"next_token":"same","orders":[{{OrderA}}]}""";
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses, """{"warehouses":[{"warehouse_code":"W1"}]}""")
            .Respond(Orders, page, page);

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(2, agent.CallsTo(Orders).Count());
        Assert.Single(batch.Orders);
        Assert.Equal(1, batch.SkipReasons["订单重复返回"]);
    }

    [Fact]
    public async Task A_platform_error_in_the_response_fails_the_read_with_its_message()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses, """{"warehouses":[{"warehouse_code":"W1"}]}""")
            .Respond(Orders, """{"error":{"code":"INVALID_ARGUMENT","message":"warehouse not found"}}""");

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Contains("warehouse not found", error);
    }

    [Fact]
    public async Task An_order_without_items_or_with_a_missing_number_is_skipped_with_its_reason()
    {
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses, """{"warehouses":[{"warehouse_code":"W1"}]}""")
            .Respond(Orders, """{"next_token":"","orders":[{"fbpi_order_nr":"F1","mp_order_nr":"N1"},{"mp_order_nr":"N2","items":[{"partner_sku":"A"}]}]}""");

        var batch = OpResultAssert.Ok(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(2, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
    }

    [Theory]
    [InlineData(Warehouses)]
    [InlineData(Orders)]
    public async Task An_expired_platform_authorization_is_reported_to_the_user(string failingApi)
    {
        var agent = new JsonScriptedAgent()
            .Respond(Warehouses, """{"warehouses":[{"warehouse_code":"W1"}]}""")
            .FailApi(failingApi, AuthExpired);

        var error = OpResultAssert.Err(await Source(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(AuthExpired, error);
    }

    [Fact]
    public async Task A_missing_access_token_fails_before_any_platform_call()
    {
        var agent = new JsonScriptedAgent();
        var source = new NoonOrderSource(agent, new TestErpTokenStore(""), new ScriptedClock(Now));

        var error = OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.NotEmpty(error);
        Assert.Empty(agent.Calls);
    }
}
