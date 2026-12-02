using System.Text.Json;
using OpResult;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;
using Xunit.Sdk;

namespace OpenERP.Api.Tests;

public sealed class TemuOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(77, TemuOrderSource.PlatformName, "测试店铺");

    private const string DefaultLines =
        """[{"productSkuId":22,"extCode":"SKU-A","purchaseQuantity":2,"adviceQuantity":3,"className":"Red","thumbUrlList":["https://img/a.jpg"]}]""";

    private static string Row(string sn, string? status = "1", string lines = DefaultLines) =>
        $$$"""{"subPurchaseOrderSn":"{{{sn}}}","originalPurchaseOrderSn":"WP-1","status":{{{status ?? "null"}}},"productId":11,"productName":"Mug","purchaseTime":1764000000123,"skuQuantityDetailList":{{{lines}}},"deliverInfo":{"deliverTime":1764100000000}}""";

    private static string Page(int total, params string[] rows) =>
        $$$"""{"success":true,"result":{"total":{{{total}}},"subOrderForSupplierList":[{{{string.Join(",", rows)}}}]}}""";

    [Fact]
    public async Task Orders_are_read_through_the_agent_and_mapped_to_snapshots()
    {
        // Given 一页一张备货单，带一个 SKU 行。
        var agent = new FakeAgent(Page(1, Row("WB-100")));

        // When 读取店铺订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 调用 temu 平台备货单接口（全托管不支持 bg.order.list.*），映射为统一快照。
        var call = Assert.Single(agent.Calls);
        Assert.Equal(("temu", 77, "bg.purchaseorderv2.get", "test-token"), (call.Platform, call.Sid, call.Api, call.Token));
        Assert.Equal("1", call.Parameters["pageNo"]);
        Assert.Equal("100", call.Parameters["pageSize"]);
        Assert.Empty(batch.SkipReasons);
        Assert.Equal(1, batch.Total);
        var order = Assert.Single(batch.Orders);
        Assert.Equal("Temu:77:WB-100", order.ErpId);
        Assert.Equal("WB-100", order.OrderNumber);
        Assert.Equal("已接单，待发货", order.Status);
        Assert.Equal(new OrderTimeValue("1764000000", "Temu"), order.Times.Created);
        Assert.Equal(new OrderTimeValue("1764100000", "Temu"), order.Times.Dispatched);
        Assert.Null(order.Times.Paid);
        var reference = Assert.Single(order.PlatformOrders);
        Assert.Equal("1", reference.StatusCode);
        var line = Assert.Single(order.Lines);
        Assert.Equal("11", line.ProductId);
        Assert.Equal("WB-100", line.Oguid);
        Assert.Equal("22", line.SkuId);
        Assert.Equal("SKU-A", line.SkuCode);
        Assert.Equal(2, line.Quantity);
        Assert.Equal("Mug", line.Name);
        Assert.Equal("Red", line.Specs);
        Assert.Equal("https://img/a.jpg", line.ImageUrl);
    }

    [Fact]
    public async Task The_window_is_a_90_day_range_in_unix_milliseconds()
    {
        // Given 固定当前时间。
        var now = new DateTimeOffset(2026, 11, 25, 20, 0, 0, TimeSpan.Zero);
        var agent = new FakeAgent(Page(0));

        // When 读取订单。
        Unwrap(await Create(agent, new FixedTime(now)).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 下单时间区间覆盖最近 90 天，值为毫秒级时间戳字符串。
        var call = Assert.Single(agent.Calls);
        Assert.Equal(now.ToUnixTimeMilliseconds().ToString(), call.Parameters["purchaseTimeTo"]);
        Assert.Equal(now.AddDays(-90).ToUnixTimeMilliseconds().ToString(), call.Parameters["purchaseTimeFrom"]);
    }

    [Fact]
    public async Task Paging_continues_until_a_short_page_and_reports_progress()
    {
        // Given 总数 101：第一页 100 条（满页），第二页 1 条。
        var first = Enumerable.Range(0, 100).Select(index => Row($"WB-{index}")).ToArray();
        var agent = new FakeAgent(Page(101, first), Page(101, Row("WB-100")));
        var progress = new List<OrderReadProgress>();

        // When 读取订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, progress.Add, TestContext.Current.CancellationToken));

        // Then 请求了第 1、2 页，共 101 张订单。
        Assert.Equal(["1", "2"], agent.Calls.Select(call => call.Parameters["pageNo"]));
        Assert.Equal(101, batch.Total);
        Assert.Equal(101, batch.Orders.Count);
        Assert.Equal("pages", progress[0].Stage);
        Assert.Equal("details", progress[^1].Stage);
        Assert.Equal(101, progress[^1].Processed);
    }

    [Fact]
    public async Task A_full_last_page_stops_when_the_total_is_reached()
    {
        // Given 总数恰好 100，第一页满页。
        var agent = new FakeAgent(Page(100, Enumerable.Range(0, 100).Select(index => Row($"WB-{index}")).ToArray()));

        // When 读取订单。Then 不再多请求一页。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Single(agent.Calls);
        Assert.Equal(100, batch.Orders.Count);
    }

    [Fact]
    public async Task An_empty_result_gives_an_empty_batch()
    {
        // Given 没有订单。
        var agent = new FakeAgent(Page(0));

        // When 读取订单。Then 空批次，没有跳过。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
    }

    [Fact]
    public async Task A_response_delivered_as_json_text_is_parsed()
    {
        // Given 旺销王 Temu 代理把平台响应作为 JSON 文本放在 content 里（真实联调 2026-12-01 发现）。
        var agent = new FakeAgent(JsonSerializer.Serialize(Page(1, Row("WB-7"))));

        // When 读取订单。Then 文本被还原并解析出订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal("WB-7", Assert.Single(batch.Orders).OrderNumber);
    }

    [Fact]
    public async Task Second_precision_timestamps_are_kept_and_other_lengths_are_ignored()
    {
        // Given 下单时间为秒级、发货时间长度异常。
        var agent = new FakeAgent(Page(1,
            """{"subPurchaseOrderSn":"WB-1","status":1,"purchaseTime":1764000000,"deliverInfo":{"deliverTime":"12345"},"skuQuantityDetailList":[{"purchaseQuantity":1}]}"""));

        // When 读取订单。Then 秒级原样保留，异常长度不记录时间。
        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Equal(new OrderTimeValue("1764000000", "Temu"), order.Times.Created);
        Assert.Null(order.Times.Dispatched);
    }

    [Theory]
    [InlineData(0, "待接单")]
    [InlineData(1, "已接单，待发货")]
    [InlineData(2, "已送货")]
    [InlineData(3, "已收货")]
    [InlineData(4, "已拒收")]
    [InlineData(5, "已验收，全部退回")]
    [InlineData(6, "已验收")]
    [InlineData(7, "已入库")]
    [InlineData(8, "作废")]
    [InlineData(9, "已超时")]
    [InlineData(10, "已取消")]
    [InlineData(99, "未知(99)")]
    public async Task The_purchase_order_status_code_is_translated(int code, string expected)
    {
        var agent = new FakeAgent(Page(1, Row("WB-1", code.ToString())));
        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Equal(expected, order.Status);
    }

    [Fact]
    public async Task Order_and_line_extras_are_kept_as_details()
    {
        // Given 备货单带母单号、类目、结算类型、紧急标记、最晚发货时间，SKU 行带送货数量与币种。
        var agent = new FakeAgent(Page(1,
            """{"subPurchaseOrderSn":"WB-1","originalPurchaseOrderSn":"WP-9","category":"拣蛋筐","settlementType":1,"urgencyType":1,"status":1,"deliverInfo":{"expectLatestDeliverTimeOrDefault":1764000000000,"receiveWarehouseName":"WH1"},"skuQuantityDetailList":[{"purchaseQuantity":1,"deliverQuantity":0,"currencyType":"CNY"}]}"""));

        // When 读取订单。Then 补充信息按名称 + 取值输出。
        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        var details = JsonSerializer.Deserialize<OrderDetail[]>(order.Details!)!;
        Assert.Contains(details, d => d is { Label: "母单号", Value: "WP-9" });
        Assert.Contains(details, d => d is { Label: "货品类目", Value: "拣蛋筐" });
        Assert.Contains(details, d => d is { Label: "结算类型", Value: "备货" });
        Assert.Contains(details, d => d is { Label: "是否紧急", Value: "是" });
        Assert.Contains(details, d => d is { Label: "收货仓", Value: "WH1" });
        Assert.Contains(details, d => d.Label == "最晚发货时间" && d.Value == "2025-11-24 16:00:00Z");
        var lineDetails = JsonSerializer.Deserialize<OrderDetail[]>(order.Lines[0].Details!)!;
        Assert.Contains(lineDetails, d => d is { Label: "已送货数量", Value: "0" });
        Assert.Contains(lineDetails, d => d is { Label: "币种", Value: "CNY" });
    }

    [Fact]
    public async Task Invalid_orders_are_skipped_with_reasons_and_the_rest_are_kept()
    {
        // Given 缺订单号、缺商品行、数量缺失、数量为负和一张正常订单（数量为字符串）。
        var agent = new FakeAgent(Page(5,
            """{"status":1,"skuQuantityDetailList":[{"purchaseQuantity":1}]}""",
            Row("WB-2", lines: "[]"),
            Row("WB-3", lines: """[{"productSkuId":1}]"""),
            Row("WB-4", lines: """[{"purchaseQuantity":-1}]"""),
            Row("WB-5", lines: """[{"purchaseQuantity":"3"}]""")));

        // When 读取订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 只保留正常订单，其余按原因计入跳过。
        var order = Assert.Single(batch.Orders);
        Assert.Equal("WB-5", order.OrderNumber);
        Assert.Equal(3, order.Lines[0].Quantity);
        Assert.Equal(5, batch.Total);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);
        Assert.Equal(2, batch.SkipReasons["商品数量格式不正确"]);
    }

    [Theory]
    [InlineData("""{"success":false,"errorCode":1000,"errorMsg":"mall not authorized"}""", "Temu 备货单列表查询失败：mall not authorized")]
    [InlineData("""{"success":false,"errorCode":1000}""", "Temu 备货单列表查询失败：1000")]
    [InlineData("""{"success":false}""", "Temu 备货单列表查询失败：未知错误")]
    [InlineData("""{"success":true,"result":{"success":false,"errorCode":2,"errorMsg":"bad param"}}""", "Temu 备货单列表查询失败：bad param")]
    [InlineData("""{"unexpected":true}""", "Temu 备货单列表响应格式不正确。")]
    [InlineData("""[]""", "Temu 备货单列表响应格式不正确。")]
    [InlineData("""{"errorMsg":"signature invalid"}""", "Temu 返回错误：signature invalid")]
    public async Task Platform_level_errors_abort_the_read(string content, string expected)
    {
        // Given 平台返回错误或无法识别的内容。
        var agent = new FakeAgent(content);

        // When 读取订单。Then 整个读取失败并给出可读原因。
        var result = await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal(expected, OpResultAssert.Err(result));
    }

    [Fact]
    public async Task Persistent_agent_errors_are_propagated_unchanged_after_retrying_the_page()
    {
        // Given 旺销王代理一直返回错误。
        var agent = new FakeAgent { Failure = "该店铺的平台与所调用的平台接口不一致。" };

        // When 读取订单。Then 同一页共尝试 3 次（首次 + 2 次重试），错误原样返回，不再翻页。
        var result = await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("该店铺的平台与所调用的平台接口不一致。", OpResultAssert.Err(result));
        Assert.Equal(3, agent.Calls.Count);
        Assert.All(agent.Calls, call => Assert.Equal("1", call.Parameters["pageNo"]));
    }

    [Fact]
    public async Task A_transient_agent_error_on_one_page_is_retried()
    {
        // Given 第一次请求失败（平台繁忙），重试后成功。
        var agent = new FakeAgent(Page(1, Row("WB-1"))) { FailFirst = 1 };

        // When 读取订单。Then 重试后拿到订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal("WB-1", Assert.Single(batch.Orders).OrderNumber);
        Assert.Equal(2, agent.Calls.Count);
    }

    [Fact]
    public async Task Reading_fails_before_calling_the_agent_when_the_erp_token_is_not_configured()
    {
        var agent = new FakeAgent(Page(0));
        var source = new TemuOrderSource(agent, new TestErpTokenStore(""), TimeProvider.System);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("尚未配置私有 ERP AccessToken。", OpResultAssert.Err(result));
        Assert.Empty(agent.Calls);
    }

    private static TemuOrderSource Create(FakeAgent agent, TimeProvider? time = null) =>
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
        string Platform, int Sid, string Api, string Token, IReadOnlyDictionary<string, string> Parameters);

    private sealed class FakeAgent : IPlatformAgentApiClient
    {
        private readonly Queue<string> _pages;

        public FakeAgent(params string[] pages) => _pages = new(pages);

        public string? Failure { get; init; }

        /// <summary>前 N 次请求返回错误，之后按页队列正常返回。</summary>
        public int FailFirst { get; init; }

        public List<AgentCall> Calls { get; } = [];

        public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
            IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
            string? method = null)
        {
            Calls.Add(new(platform, sid, api, accessToken.Value, parameters));
            if (Calls.Count <= FailFirst)
                return Task.FromResult<OpResult<JsonElement>>(OpResults.Err("旺销王平台接口调用失败。"));
            if (Failure is not null)
                return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(Failure));
            using var document = JsonDocument.Parse(_pages.Dequeue());
            return Task.FromResult(OpResults.Ok(document.RootElement.Clone()));
        }
    }
}
