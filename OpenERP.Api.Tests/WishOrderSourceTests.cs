using System.Globalization;
using System.Text.Json;
using OpResult;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;
using Xunit.Sdk;

namespace OpenERP.Api.Tests;

public sealed class WishOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(99, WishOrderSource.PlatformName, "Wish 店铺");
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private const string RowTemplate = """
        {@ID@"state":"@STATE@","released_at":"@RELEASED@","updated_at":"2026-11-30T12:00:00Z",
         "product_information":{"id":"P1","variation_id":"V1","sku":"SKU-W","name":"Phone case","color":"Black","size":"L","variation_image_url":"https://img/w.jpg"},
         "order_payment":{"general_payment_details":{@QUANTITY@
           "product_price":{"amount":3.5,"currency_code":"USD"},"payment_total":{"amount":6.1,"currency_code":"USD"},
           "customer_paid_prices_detail":{"total":{"amount":9.25,"currency_code":"USD"}}}},
         "full_address":{"shipping_detail":{"name":"Alice","country_code":"US"}},
         "tracking_information":[{"tracking_number":"TRK1","shipping_provider":{"name":"UPS"}}],
         "fulfillment_records":[{"event_type":"ORDER_RELEASED","event_time":"2026-11-30T10:20:30Z"},{"event_type":"MARK_SHIPPED","event_time":"2026-12-01T01:02:03.456Z"}],
         "warehouse_information":{"warehouse_name":"WH-A"},
         "fulfillment_order_types":["WISH_EXPRESS"]@EXTRA@}
        """;

    private static string Row(string? id, string state = "APPROVED", string released = "2026-11-30T10:20:30.000Z",
        string? quantity = "2", string extra = "") =>
        RowTemplate.Replace("@ID@", id is null ? "" : $"\"id\":\"{id}\",").Replace("@STATE@", state)
            .Replace("@RELEASED@", released).Replace("@QUANTITY@", quantity is null ? "" : $"\"product_quantity\":{quantity},")
            .Replace("@EXTRA@", extra);

    private static string Data(params string[] rows) => $$"""{"code":0,"message":"","data":[{{string.Join(",", rows)}}]}""";

    [Fact]
    public async Task Orders_are_read_through_the_wish_agent_and_mapped_to_snapshots()
    {
        // Given 一张订单。
        var agent = new FakeAgent(Data(Row("O-1")));

        // When 读取店铺订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 用 GET /api/v3/orders，限定放单时间区间。
        var call = Assert.Single(agent.Calls);
        Assert.Equal(("wish", 99, "/api/v3/orders", "get", "test-token"), (call.Platform, call.Sid, call.Api, call.Method, call.Token));
        Assert.Equal("50", call.Parameters["limit"]);
        Assert.Equal("released_at.desc", call.Parameters["sort_by"]);
        Assert.Equal("2026-12-01T08:00:00.000Z", call.Parameters["released_at_max"]);
        Assert.Equal("2026-09-02T08:00:00.000Z", call.Parameters["released_at_min"]);
        Assert.Empty(batch.SkipReasons);
        Assert.Equal(1, batch.Total);
        var order = Assert.Single(batch.Orders);
        Assert.Equal("Wish:99:O-1", order.ErpId);
        Assert.Equal("O-1", order.OrderNumber);
        Assert.Equal("Wish", order.Platform);
        Assert.Equal("待发货", order.Status);
        Assert.Equal(new OrderTimeValue("2026-11-30T10:20:30Z", "Wish"), order.Times.Created);
        Assert.Equal(new OrderTimeValue("2026-12-01T01:02:03Z", "Wish"), order.Times.Dispatched);
        Assert.Null(order.Times.Refunded);
        Assert.Equal("Alice", order.Buyer);
        Assert.Equal("UPS", order.Logistics);
        Assert.Equal(9.25m, order.TotalAmount);
        Assert.Equal("USD", order.TotalCurrency);
        Assert.Equal(6.1m, order.IncomeCost);
        var reference = Assert.Single(order.PlatformOrders);
        Assert.Equal(("O-1", "APPROVED"), (reference.PoNumber, reference.StatusCode));
        var line = Assert.Single(order.Lines);
        Assert.Equal(("P1", "V1", "SKU-W", 2), (line.ProductId, line.SkuId, line.SkuCode, line.Quantity));
        Assert.Equal("Phone case", line.Name);
        Assert.Equal("https://img/w.jpg", line.ImageUrl);
        Assert.Equal("Black / L", line.Specs);
        Assert.Equal(3.5m, line.UnitPrice);
        Assert.Equal("USD", line.Currency);
        var details = JsonSerializer.Deserialize<OrderDetail[]>(order.Details!)!;
        Assert.Contains(details, d => d is { Label: "订单类型", Value: "WISH_EXPRESS" });
        Assert.Contains(details, d => d is { Label: "买家国家", Value: "US" });
        Assert.Contains(details, d => d is { Label: "运单号", Value: "TRK1" });
    }

    [Fact]
    public async Task A_full_page_narrows_the_window_to_the_oldest_order_and_duplicates_are_dropped()
    {
        // Given 第一页满页 50 条（放单时间递减，最早 11-20），第二页含与边界同一时刻的重复订单和 2 张更早的订单。
        var first = Enumerable.Range(0, 50)
            .Select(index => Row($"O-{index}", released: Released(20 + index * 0.2))).ToArray();
        var oldest = Released(20 + 49 * 0.2);
        var agent = new FakeAgent(Data(first), Data(first[^1], Row("O-50", released: "2026-10-20T00:00:00Z"), Row("O-51", released: "2026-10-19T00:00:00Z")));
        var progress = new List<OrderReadProgress>();

        // When 读取订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, progress.Add, TestContext.Current.CancellationToken));

        // Then 第二次请求的区间上限收缩到第一页最早订单，重复的订单只算一次。
        Assert.Equal(2, agent.Calls.Count);
        Assert.Equal(
            DateTimeOffset.Parse(oldest, CultureInfo.InvariantCulture).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            agent.Calls[1].Parameters["released_at_max"]);
        Assert.Equal(agent.Calls[0].Parameters["released_at_min"], agent.Calls[1].Parameters["released_at_min"]);
        Assert.Equal(52, batch.Total);
        Assert.Equal(52, batch.Orders.Count);
        Assert.Equal(52, batch.Orders.Select(order => order.OrderNumber).Distinct().Count());
        Assert.Equal("pages", progress[0].Stage);
        Assert.Equal(52, progress[^1].Processed);
    }

    [Fact]
    public async Task Paging_stops_with_a_partial_result_when_a_whole_page_is_the_same_moment()
    {
        // Given 50 张订单同一时刻放单，第二次请求返回的仍是这 50 张（无法再向前推进）。
        var same = Enumerable.Range(0, 50).Select(index => Row($"O-{index}", released: "2026-11-20T00:00:00Z")).ToArray();
        var agent = new FakeAgent(Data(same), Data(same));

        // When 读取订单。Then 不会死循环：读到 50 张后停止。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal(50, batch.Orders.Count);
        Assert.True(agent.Calls.Count <= 2);
    }

    [Fact]
    public async Task An_empty_result_gives_an_empty_batch()
    {
        var agent = new FakeAgent(Data());

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task The_platform_response_delivered_as_a_json_string_is_parsed()
    {
        var agent = new FakeAgent(JsonSerializer.Serialize(Data(Row("O-S"))));

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal("O-S", Assert.Single(batch.Orders).OrderNumber);
    }

    [Theory]
    [InlineData("APPROVED", "待发货")]
    [InlineData("SHIPPED", "已发货")]
    [InlineData("REFUNDED", "已退款")]
    [InlineData("REQUIRE_REVIEW", "平台审核中")]
    [InlineData("DECLINED", "支付异常")]
    [InlineData("SOMETHING_NEW", "SOMETHING_NEW")]
    public async Task The_order_state_is_translated(string state, string expected)
    {
        var agent = new FakeAgent(Data(Row("O-1", state)));

        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Equal(expected, order.Status);
        Assert.Equal(state, Assert.Single(order.PlatformOrders).StatusCode);
    }

    [Theory]
    [InlineData("2026-11-30T10:20:30Z", "2026-11-30T10:20:30Z")]
    [InlineData("2026-11-30T10:20:30.123456789Z", "2026-11-30T10:20:30Z")]
    [InlineData("2026-11-30T18:20:30+08:00", "2026-11-30T10:20:30Z")]
    [InlineData("2026-11-30T10:20:30", "2026-11-30T10:20:30Z")]
    public async Task Timestamps_are_normalised_to_utc_iso_text(string raw, string expected)
    {
        var agent = new FakeAgent(Data(Row("O-1", released: raw)));

        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Equal(new OrderTimeValue(expected, "Wish"), order.Times.Created);
    }

    [Fact]
    public async Task Unparseable_timestamps_are_not_recorded_and_refunds_set_the_refund_time()
    {
        // Given 放单时间无法解析，订单有退款。
        var agent = new FakeAgent(Data(Row("O-1", "REFUNDED", released: "yesterday", extra: ""","refunds":[{"refund_time":"2026-12-01T02:00:00Z"}]""")));

        // When 读取订单。Then 创建时间为空，退款时间有值。
        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Null(order.Times.Created);
        Assert.Equal(new OrderTimeValue("2026-12-01T02:00:00Z", "Wish"), order.Times.Refunded);
    }

    [Fact]
    public async Task Invalid_orders_are_skipped_with_reasons_and_the_rest_are_kept()
    {
        // Given 缺订单号、缺数量、数量为负和一张正常订单。
        var agent = new FakeAgent(Data(
            Row(null), Row("O-2", quantity: null), Row("O-3", quantity: "-1"), Row("O-4", quantity: "1")));

        // When 读取订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 只保留正常订单，其余按原因计入跳过。
        Assert.Equal("O-4", Assert.Single(batch.Orders).OrderNumber);
        Assert.Equal(4, batch.Total);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(2, batch.SkipReasons["商品数量格式不正确"]);
    }

    [Theory]
    [InlineData("""{"code":1001,"message":"invalid token","data":null}""", "Wish 订单列表查询失败：invalid token")]
    [InlineData("""{"code":1001}""", "Wish 订单列表查询失败：1001")]
    [InlineData("""{"code":0,"message":"oops"}""", "Wish 返回错误：oops")]
    [InlineData("""{"unexpected":true}""", "Wish 订单列表响应格式不正确。")]
    [InlineData("""{"code":0,"data":{}}""", "Wish 订单列表响应格式不正确。")]
    [InlineData("""[]""", "Wish 订单列表响应格式不正确。")]
    [InlineData("\"not json\"", "Wish 订单列表响应格式不正确。")]
    public async Task Platform_level_errors_abort_the_read(string content, string expected)
    {
        var agent = new FakeAgent(content);

        var result = await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal(expected, OpResultAssert.Err(result));
    }

    [Theory]
    [InlineData("该店铺的平台授权已失效，请在旺销王重新授权后重试。")]
    [InlineData("该店铺的平台与所调用的平台接口不一致。")]
    [InlineData("该店铺尚未在旺销王完成平台授权。")]
    public async Task Agent_errors_including_authorization_failures_are_propagated_unchanged(string message)
    {
        var agent = new FakeAgent { Failure = message };

        var result = await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal(message, OpResultAssert.Err(result));
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task Reading_fails_before_calling_the_agent_when_the_erp_token_is_not_configured()
    {
        var agent = new FakeAgent(Data());
        var source = new WishOrderSource(agent, new TestErpTokenStore(""), TimeProvider.System);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("尚未配置私有 ERP AccessToken。", OpResultAssert.Err(result));
        Assert.Empty(agent.Calls);
    }

    private static string Released(double daysAgo) =>
        Now.AddDays(-daysAgo).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static WishOrderSource Create(FakeAgent agent) =>
        new(agent, new TestErpTokenStore("test-token"), new FixedTime(Now));

    private static OrderImportBatch Unwrap(OpResult<OrderImportBatch> result)
    {
        if (result.IsErr)
            throw new XunitException(OpResultAssert.Err(result));
        return result.Value;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record AgentCall(
        string Platform, int Sid, string Api, string? Method, string Token, IReadOnlyDictionary<string, string> Parameters);

    private sealed class FakeAgent : IPlatformAgentApiClient
    {
        private readonly Queue<string> _pages;

        public FakeAgent(params string[] pages) => _pages = new(pages);

        public string? Failure { get; init; }

        public List<AgentCall> Calls { get; } = [];

        public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
            IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
            string? method = null)
        {
            Calls.Add(new(platform, sid, api, method, accessToken.Value, parameters));
            if (Failure is not null)
                return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(Failure));
            using var document = JsonDocument.Parse(_pages.Dequeue());
            return Task.FromResult(OpResults.Ok(document.RootElement.Clone()));
        }
    }
}
