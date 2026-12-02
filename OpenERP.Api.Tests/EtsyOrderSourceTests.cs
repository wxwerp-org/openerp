using System.Text.Json;
using OpResult;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;
using Xunit.Sdk;

namespace OpenERP.Api.Tests;

public sealed class EtsyOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(66, EtsyOrderSource.PlatformName, "Etsy 店铺");

    private const string Transaction =
        """{"transaction_id":501,"title":"Handmade mug","quantity":2,"listing_id":9001,"product_id":7001,"sku":"MUG-1","paid_timestamp":1764000100,"shipped_timestamp":1764200000,"price":{"amount":1250,"divisor":100,"currency_code":"USD"},"shipping_cost":{"amount":300,"divisor":100,"currency_code":"USD"},"variations":[{"formatted_name":"Color","formatted_value":"Blue"},{"formatted_name":"Size","formatted_value":"L"}],"shipping_method":"Standard","expected_ship_date":1764300000}""";

    private static string Receipt(string? id, string status = "paid", string transactions = Transaction) =>
        "{" + (id is null ? "" : $"\"receipt_id\":{id},") +
        $"\"status\":\"{status}\",\"is_paid\":true,\"is_shipped\":false,\"name\":\"Bob\",\"country_iso\":\"US\",\"payment_method\":\"cc\",\"is_gift\":true," +
        "\"created_timestamp\":1764000000,\"grandtotal\":{\"amount\":2850,\"divisor\":100,\"currency_code\":\"USD\"}," +
        "\"subtotal\":{\"amount\":2500,\"divisor\":100,\"currency_code\":\"USD\"},\"total_shipping_cost\":{\"amount\":350,\"divisor\":100,\"currency_code\":\"USD\"}," +
        "\"shipments\":[{\"shipment_notification_timestamp\":1764200100,\"carrier_name\":\"USPS\",\"tracking_code\":\"TRK9\"}]," +
        $"\"transactions\":[{transactions}]}}";

    private static string Page(int count, params string[] receipts) =>
        $$"""{"count":{{count}},"results":[{{string.Join(",", receipts)}}]}""";

    [Fact]
    public async Task Receipts_are_read_through_the_etsy_agent_and_mapped_to_snapshots()
    {
        // Given 一张收据，含一个商品行。
        var agent = new FakeAgent(Page(1, Receipt("1001")));

        // When 读取店铺订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 用 GET 收据列表接口（shop_id 由旺销王填入，不传）。
        var call = Assert.Single(agent.Calls);
        Assert.Equal(("etsy", 66, "/v3/application/shops/{shop_id}/receipts", "get", "test-token"),
            (call.Platform, call.Sid, call.Api, call.Method, call.Token));
        Assert.Equal("100", call.Parameters["limit"]);
        Assert.Equal("0", call.Parameters["offset"]);
        Assert.DoesNotContain("shop_id", call.Parameters.Keys);
        Assert.Empty(batch.SkipReasons);
        Assert.Equal(1, batch.Total);
        var order = Assert.Single(batch.Orders);
        Assert.Equal("Etsy:66:1001", order.ErpId);
        Assert.Equal("1001", order.OrderNumber);
        Assert.Equal("Etsy", order.Platform);
        Assert.Equal("待发货", order.Status);
        Assert.Equal(new OrderTimeValue("1764000000", "Etsy"), order.Times.Created);
        Assert.Equal(new OrderTimeValue("1764000100", "Etsy"), order.Times.Paid);
        Assert.Equal(new OrderTimeValue("1764200100", "Etsy"), order.Times.Dispatched);
        Assert.Null(order.Times.Refunded);
        Assert.Equal("Bob", order.Buyer);
        Assert.Equal("USPS", order.Logistics);
        Assert.Equal(28.5m, order.TotalAmount);
        Assert.Equal("USD", order.TotalCurrency);
        var reference = Assert.Single(order.PlatformOrders);
        Assert.Equal(("1001", "paid"), (reference.PoNumber, reference.StatusCode));
        var line = Assert.Single(order.Lines);
        Assert.Equal(("9001", "501", "7001", "MUG-1", 2), (line.ProductId, line.Oguid, line.SkuId, line.SkuCode, line.Quantity));
        Assert.Equal("Handmade mug", line.Name);
        Assert.Equal("Color: Blue / Size: L", line.Specs);
        Assert.Equal(12.5m, line.UnitPrice);
        Assert.Equal("USD", line.Currency);
        var details = JsonSerializer.Deserialize<OrderDetail[]>(order.Details!)!;
        Assert.Contains(details, d => d is { Label: "买家国家", Value: "US" });
        Assert.Contains(details, d => d is { Label: "商品小计", Value: "25.00 USD" });
        Assert.Contains(details, d => d is { Label: "运费", Value: "3.50 USD" });
        Assert.Contains(details, d => d is { Label: "是否礼品", Value: "是" });
        Assert.Contains(details, d => d is { Label: "运单号", Value: "TRK9" });
        var lineDetails = JsonSerializer.Deserialize<OrderDetail[]>(line.Details!)!;
        Assert.Contains(lineDetails, d => d is { Label: "发货方式", Value: "Standard" });
        Assert.Contains(lineDetails, d => d.Label == "最晚发货日期" && d.Value == "2025-11-28 03:20:00Z");
    }

    [Fact]
    public async Task The_window_is_a_90_day_created_range_in_unix_seconds()
    {
        var now = new DateTimeOffset(2026, 11, 25, 20, 0, 0, TimeSpan.Zero);
        var agent = new FakeAgent(Page(0));

        Unwrap(await Create(agent, new FixedTime(now)).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        var call = Assert.Single(agent.Calls);
        Assert.Equal(now.ToUnixTimeSeconds().ToString(), call.Parameters["max_created"]);
        Assert.Equal(now.AddDays(-90).ToUnixTimeSeconds().ToString(), call.Parameters["min_created"]);
    }

    [Fact]
    public async Task Paging_advances_the_offset_until_a_short_page_and_reports_progress()
    {
        // Given 总数 101：第一页 100 条（满页），第二页 1 条。
        var first = Enumerable.Range(1, 100).Select(index => Receipt(index.ToString())).ToArray();
        var agent = new FakeAgent(Page(101, first), Page(101, Receipt("101")));
        var progress = new List<OrderReadProgress>();

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, progress.Add, TestContext.Current.CancellationToken));

        Assert.Equal(["0", "100"], agent.Calls.Select(call => call.Parameters["offset"]));
        Assert.Equal(101, batch.Total);
        Assert.Equal(101, batch.Orders.Count);
        Assert.Equal("pages", progress[0].Stage);
        Assert.Equal("details", progress[^1].Stage);
        Assert.Equal(101, progress[^1].Processed);
    }

    [Fact]
    public async Task A_full_last_page_stops_when_the_count_is_reached()
    {
        var agent = new FakeAgent(Page(100, Enumerable.Range(1, 100).Select(index => Receipt(index.ToString())).ToArray()));

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Single(agent.Calls);
        Assert.Equal(100, batch.Orders.Count);
    }

    [Fact]
    public async Task A_receipt_repeated_across_pages_is_counted_once()
    {
        // Given 翻页期间有新订单进来，第二页的第一张与第一页最后一张是同一张收据。
        var first = Enumerable.Range(1, 100).Select(index => Receipt(index.ToString())).ToArray();
        var agent = new FakeAgent(Page(101, first), Page(101, first[^1], Receipt("101")));

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(101, batch.Total);
        Assert.Equal(101, batch.Orders.Select(order => order.OrderNumber).Distinct().Count());
    }

    [Fact]
    public async Task An_empty_result_gives_an_empty_batch()
    {
        var agent = new FakeAgent(Page(0));

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
    }

    [Fact]
    public async Task The_platform_response_delivered_as_a_json_string_is_parsed()
    {
        var agent = new FakeAgent(JsonSerializer.Serialize(Page(1, Receipt("7"))));

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal("7", Assert.Single(batch.Orders).OrderNumber);
    }

    [Theory]
    [InlineData("paid", false, "待发货")]
    [InlineData("paid", true, "已发货")]
    [InlineData("completed", true, "已完成")]
    [InlineData("open", false, "待付款")]
    [InlineData("payment processing", false, "付款处理中")]
    [InlineData("canceled", false, "已取消")]
    [InlineData("something new", false, "something new")]
    public async Task The_receipt_status_is_translated(string status, bool shipped, string expected)
    {
        var receipt = Receipt("1", status).Replace("\"is_shipped\":false", $"\"is_shipped\":{(shipped ? "true" : "false")}");
        var agent = new FakeAgent(Page(1, receipt));

        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Equal(expected, order.Status);
        Assert.Equal(status, Assert.Single(order.PlatformOrders).StatusCode);
    }

    [Fact]
    public async Task Timestamps_that_are_not_ten_digit_seconds_are_ignored_and_the_earliest_value_wins()
    {
        // Given 创建时间是毫秒（13 位），两个商品行的付款时间不同。
        var transactions = Transaction.Replace("\"paid_timestamp\":1764000100", "\"paid_timestamp\":1764000900") + "," + Transaction.Replace("\"transaction_id\":501", "\"transaction_id\":502");
        var receipt = Receipt("1", transactions: transactions).Replace("\"created_timestamp\":1764000000", "\"created_timestamp\":1764000000000");
        var agent = new FakeAgent(Page(1, receipt));

        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);

        // Then 毫秒的创建时间不记录，付款时间取最早的。
        Assert.Null(order.Times.Created);
        Assert.Equal(new OrderTimeValue("1764000100", "Etsy"), order.Times.Paid);
        Assert.Equal(2, order.Lines.Count);
    }

    [Fact]
    public async Task Missing_or_zero_divisors_leave_amounts_empty()
    {
        var transactions = Transaction.Replace("\"divisor\":100,\"currency_code\":\"USD\"},\"shipping_cost\"", "\"divisor\":0,\"currency_code\":\"USD\"},\"shipping_cost\"");
        var agent = new FakeAgent(Page(1, Receipt("1", transactions: transactions)));

        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Null(order.Lines[0].UnitPrice);
        Assert.Equal(28.5m, order.TotalAmount);
    }

    [Fact]
    public async Task Invalid_receipts_are_skipped_with_reasons_and_the_rest_are_kept()
    {
        // Given 缺订单号、缺商品行、数量缺失、数量为负和一张正常收据（数量为字符串）。
        var agent = new FakeAgent(Page(5,
            Receipt(null),
            Receipt("2", transactions: ""),
            Receipt("3", transactions: """{"transaction_id":1}"""),
            Receipt("4", transactions: """{"transaction_id":1,"quantity":-1}"""),
            Receipt("5", transactions: """{"transaction_id":1,"quantity":"3"}""")));

        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        var order = Assert.Single(batch.Orders);
        Assert.Equal("5", order.OrderNumber);
        Assert.Equal(3, order.Lines[0].Quantity);
        Assert.Equal(5, batch.Total);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);
        Assert.Equal(2, batch.SkipReasons["商品数量格式不正确"]);
    }

    [Theory]
    [InlineData("""{"error":"Invalid auth credentials."}""", "Etsy 订单列表查询失败：Invalid auth credentials.")]
    [InlineData("""{"message":"rate limited"}""", "Etsy 订单列表查询失败：rate limited")]
    [InlineData("""{"unexpected":true}""", "Etsy 订单列表响应格式不正确。")]
    [InlineData("""{"results":{}}""", "Etsy 订单列表响应格式不正确。")]
    [InlineData("""[]""", "Etsy 订单列表响应格式不正确。")]
    [InlineData("\"not json\"", "Etsy 订单列表响应格式不正确。")]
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
        var agent = new FakeAgent(Page(0));
        var source = new EtsyOrderSource(agent, new TestErpTokenStore(""), TimeProvider.System);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("尚未配置私有 ERP AccessToken。", OpResultAssert.Err(result));
        Assert.Empty(agent.Calls);
    }

    private static EtsyOrderSource Create(FakeAgent agent, TimeProvider? time = null) =>
        new(agent, new TestErpTokenStore("test-token"), time ?? TimeProvider.System);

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
