using System.Text.Json;
using OpResult;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;
using Xunit.Sdk;

namespace OpenERP.Api.Tests;

public sealed class TemuPopOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(77, TemuPopOrderSource.PlatformName, "测试店铺");

    private static string Row(string parentSn, string? status = "2", string orderList =
        """[{"orderSn":"PO-1","goodsId":11,"skuId":22,"quantity":2,"goodsName":"Mug","thumbUrl":"https://img/a.jpg","spec":"Red","productList":[{"extCode":"SKU-A"}]}]""") =>
        $$"""{"parentOrderMap":{"parentOrderSn":"{{parentSn}}","parentOrderStatus":{{status ?? "null"}},"parentOrderTime":1764000000,"parentShippingTime":1764100000},"orderList":{{orderList}}}""";

    private static string Page(int total, params string[] rows) =>
        $$$"""{"success":true,"result":{"totalItemNum":{{{total}}},"pageItems":[{{{string.Join(",", rows)}}}]}}""";

    [Fact]
    public async Task Orders_are_read_through_the_agent_and_mapped_to_snapshots()
    {
        // Given 一页一张父订单，带一个子订单。
        var agent = new FakeAgent(Page(1, Row("PO-100")));

        // When 读取店铺订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 调用 temu 平台订单列表接口，映射为统一快照。
        var call = Assert.Single(agent.Calls);
        Assert.Equal(("temupop", 77, "bg.order.list.v2.get", "test-token"), (call.Platform, call.Sid, call.Api, call.Token));
        Assert.Equal("1", call.Parameters["pageNumber"]);
        Assert.Equal("100", call.Parameters["pageSize"]);
        Assert.Equal("""["fulfillBySeller","fulfillByCooperativeWarehouse"]""", call.Parameters["fulfillmentTypeList"]);
        Assert.Empty(batch.SkipReasons);
        Assert.Equal(1, batch.Total);
        var order = Assert.Single(batch.Orders);
        Assert.Equal("TemuPop:77:PO-100", order.ErpId);
        Assert.Equal("PO-100", order.OrderNumber);
        Assert.Equal("待发货", order.Status);
        Assert.Equal(new OrderTimeValue("1764000000", "Temu"), order.Times.Created);
        Assert.Equal(new OrderTimeValue("1764100000", "Temu"), order.Times.Dispatched);
        Assert.Null(order.Times.Paid);
        var reference = Assert.Single(order.PlatformOrders);
        Assert.Equal("2", reference.StatusCode);
        var line = Assert.Single(order.Lines);
        Assert.Equal("11", line.ProductId);
        Assert.Equal("PO-1", line.Oguid);
        Assert.Equal("22", line.SkuId);
        Assert.Equal("SKU-A", line.SkuCode);
        Assert.Equal(2, line.Quantity);
        Assert.Equal("Mug", line.Name);
        Assert.Equal("Red", line.Specs);
    }

    [Fact]
    public async Task Every_area_gateway_is_asked_and_unauthorized_areas_are_skipped()
    {
        // Given 店铺只有 EU 区域授权：US-us、US-global 返回没有授权，EU 有一张订单。
        var agent = new FakeAgent(Page(1, Row("PO-EU"))) { UnauthorizedAreas = ["US-us", "US-global"] };

        // When 读取订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 三个区域都被询问，只有 EU 的订单被读到。
        Assert.Equal(["US-us", "US-global", "EU"], agent.AreasAsked);
        Assert.Equal("PO-EU", Assert.Single(batch.Orders).OrderNumber);
    }

    [Fact]
    public async Task Orders_from_several_authorized_areas_are_combined()
    {
        // Given US-us 与 EU 都有授权，各一张订单。
        var agent = new FakeAgent(Page(1, Row("PO-US")), Page(1, Row("PO-EU"))) { UnauthorizedAreas = ["US-global"] };

        // When 读取订单。Then 订单合并，总数为两区域之和。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal(["PO-US", "PO-EU"], batch.Orders.Select(order => order.OrderNumber));
        Assert.Equal(2, batch.Total);
    }

    [Fact]
    public async Task A_shop_without_any_area_authorization_fails_with_a_clear_reason()
    {
        // Given 三个区域都没有授权（2026-12-01 联调时 PawPopShop 等店铺的真实情况）。
        var agent = new FakeAgent { UnauthorizedAreas = ["US-us", "US-global", "EU"] };

        // When 读取订单。Then 失败并提示去旺销王做区域授权，没有读到任何订单。
        var result = await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Contains("区域", OpResultAssert.Err(result));
        Assert.Contains("授权", OpResultAssert.Err(result));
        Assert.Empty(agent.Calls);
    }

    [Fact]
    public async Task The_window_is_a_90_day_range_in_unix_seconds()
    {
        // Given 固定当前时间。
        var now = new DateTimeOffset(2026, 11, 25, 20, 0, 0, TimeSpan.Zero);
        var agent = new FakeAgent(Page(0));

        // When 读取订单。
        Unwrap(await Create(agent, new FixedTime(now)).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 创建时间区间覆盖最近 90 天，值为秒级时间戳字符串。
        var call = Assert.Single(agent.Calls);
        Assert.Equal(now.ToUnixTimeSeconds().ToString(), call.Parameters["createBefore"]);
        Assert.Equal(now.AddDays(-90).ToUnixTimeSeconds().ToString(), call.Parameters["createAfter"]);
    }

    [Fact]
    public async Task Paging_continues_until_a_short_page_and_reports_progress()
    {
        // Given 总数 101：第一页 100 条（满页），第二页 1 条。
        var first = Enumerable.Range(0, 100).Select(index => Row($"PO-{index}")).ToArray();
        var agent = new FakeAgent(Page(101, first), Page(101, Row("PO-100")));
        var progress = new List<OrderReadProgress>();

        // When 读取订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, progress.Add, TestContext.Current.CancellationToken));

        // Then 请求了第 1、2 页，共 101 张订单。
        Assert.Equal(["1", "2"], agent.Calls.Select(call => call.Parameters["pageNumber"]));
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
        var agent = new FakeAgent(Page(100, Enumerable.Range(0, 100).Select(index => Row($"PO-{index}")).ToArray()));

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
    public async Task The_response_wrapped_in_an_inner_response_object_is_read_the_same_way()
    {
        // Given 分页数据再包了一层 response。
        var agent = new FakeAgent("""{"success":true,"result":{"response":{"totalItemNum":1,"pageItems":[""" + Row("PO-9") + "]}}}");

        // When 读取订单。Then 订单被读到。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal("PO-9", Assert.Single(batch.Orders).OrderNumber);
    }

    [Fact]
    public async Task The_platform_response_delivered_as_a_json_string_is_parsed()
    {
        // Given 旺销王的 TemuPop 代理把平台响应作为 JSON 字符串放在 content 里（2026-12-01 真实响应）。
        var inner = Page(1, Row("PO-S"));
        var agent = new FakeAgent(JsonSerializer.Serialize(inner));

        // When 读取订单。Then 字符串被解析后正常读到订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));
        Assert.Equal("PO-S", Assert.Single(batch.Orders).OrderNumber);
    }

    [Fact]
    public async Task A_platform_error_delivered_as_a_json_string_keeps_its_message()
    {
        var agent = new FakeAgent(JsonSerializer.Serialize("""{"success":false,"errorCode":7000016,"errorMsg":"type not exists."}"""));

        var result = await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("Temu 订单列表查询失败：type not exists.", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task Millisecond_timestamps_are_converted_to_seconds_and_other_lengths_are_ignored()
    {
        // Given 创建时间为毫秒级、发货时间长度异常。
        var agent = new FakeAgent(Page(1,
            """{"parentOrderMap":{"parentOrderSn":"PO-1","parentOrderStatus":2,"parentOrderTime":1764000000123,"parentShippingTime":"12345"},"orderList":[{"orderSn":"S","quantity":1}]}"""));

        // When 读取订单。Then 毫秒换算成秒，异常长度不记录时间。
        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Equal(new OrderTimeValue("1764000000", "Temu"), order.Times.Created);
        Assert.Null(order.Times.Dispatched);
    }

    [Theory]
    [InlineData(1, "待处理")]
    [InlineData(2, "待发货")]
    [InlineData(3, "已取消")]
    [InlineData(4, "已发货")]
    [InlineData(5, "已收货")]
    [InlineData(41, "部分发货")]
    [InlineData(51, "部分收货")]
    [InlineData(99, "未知(99)")]
    public async Task The_parent_order_status_code_is_translated(int code, string expected)
    {
        var agent = new FakeAgent(Page(1, Row("PO-1", code.ToString())));
        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        Assert.Equal(expected, order.Status);
    }

    [Fact]
    public async Task Order_and_line_extras_are_kept_as_details()
    {
        // Given 父订单带支付方式、地区、最晚发货时间，子订单带履约类型与发货仓。
        var agent = new FakeAgent(Page(1,
            """{"parentOrderMap":{"parentOrderSn":"PO-1","parentOrderStatus":2,"orderPaymentType":"CARD","regionId":211,"siteId":100,"expectShipLatestTime":1764000000},"orderList":[{"orderSn":"S1","quantity":1,"fulfillmentType":"fulfillBySeller","inventoryDeductionWarehouseName":"WH1"}]}"""));

        // When 读取订单。Then 补充信息按名称 + 取值输出。
        var order = Assert.Single(Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)).Orders);
        var details = JsonSerializer.Deserialize<OrderDetail[]>(order.Details!)!;
        Assert.Contains(details, d => d is { Label: "支付方式", Value: "CARD" });
        Assert.Contains(details, d => d is { Label: "区域编号", Value: "211" });
        Assert.Contains(details, d => d is { Label: "站点编号", Value: "100" });
        Assert.Contains(details, d => d.Label == "最晚发货时间" && d.Value == "2025-11-24 16:00:00Z");
        var lineDetails = JsonSerializer.Deserialize<OrderDetail[]>(order.Lines[0].Details!)!;
        Assert.Contains(lineDetails, d => d is { Label: "履约类型", Value: "fulfillBySeller" });
        Assert.Contains(lineDetails, d => d is { Label: "发货仓", Value: "WH1" });
    }

    [Fact]
    public async Task Invalid_orders_are_skipped_with_reasons_and_the_rest_are_kept()
    {
        // Given 缺订单号、缺商品行、数量缺失、数量为负和一张正常订单（数量为字符串）。
        var agent = new FakeAgent(Page(5,
            """{"parentOrderMap":{"parentOrderStatus":2},"orderList":[{"orderSn":"S","quantity":1}]}""",
            Row("PO-2", orderList: "[]"),
            Row("PO-3", orderList: """[{"orderSn":"S","goodsId":1}]"""),
            Row("PO-4", orderList: """[{"orderSn":"S","quantity":-1}]"""),
            Row("PO-5", orderList: """[{"orderSn":"S","quantity":"3"}]""")));

        // When 读取订单。
        var batch = Unwrap(await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        // Then 只保留正常订单，其余按原因计入跳过。
        var order = Assert.Single(batch.Orders);
        Assert.Equal("PO-5", order.OrderNumber);
        Assert.Equal(3, order.Lines[0].Quantity);
        Assert.Equal(5, batch.Total);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);
        Assert.Equal(2, batch.SkipReasons["商品数量格式不正确"]);
    }

    [Theory]
    [InlineData("""{"success":false,"errorCode":1000,"errorMsg":"mall not authorized"}""", "Temu 订单列表查询失败：mall not authorized")]
    [InlineData("""{"success":false,"errorCode":1000}""", "Temu 订单列表查询失败：1000")]
    [InlineData("""{"success":false}""", "Temu 订单列表查询失败：未知错误")]
    [InlineData("""{"success":true,"result":{"success":false,"errorCode":2,"errorMsg":"bad param"}}""", "Temu 订单列表查询失败：bad param")]
    [InlineData("""{"success":true,"result":{"success":false,"errorCode":2}}""", "Temu 订单列表查询失败：2")]
    [InlineData("""{"unexpected":true}""", "Temu 订单列表响应格式不正确。")]
    [InlineData("""[]""", "Temu 订单列表响应格式不正确。")]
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
    public async Task Agent_errors_are_propagated_unchanged_and_stop_paging()
    {
        // Given 旺销王代理返回错误。
        var agent = new FakeAgent { Failure = "该店铺的平台与所调用的平台接口不一致。" };

        // When 读取订单。Then 错误原样返回，只调用了一次。
        var result = await Create(agent).ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("该店铺的平台与所调用的平台接口不一致。", OpResultAssert.Err(result));
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task Reading_fails_before_calling_the_agent_when_the_erp_token_is_not_configured()
    {
        var agent = new FakeAgent(Page(0));
        var source = new TemuPopOrderSource(agent, new TestErpTokenStore(""), TimeProvider.System);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);
        Assert.Equal("尚未配置私有 ERP AccessToken。", OpResultAssert.Err(result));
        Assert.Empty(agent.Calls);
    }

    private static TemuPopOrderSource Create(FakeAgent agent, TimeProvider? time = null) =>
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

        /// <summary>店铺没有授权的区域；默认只有 US-us 有授权。</summary>
        public HashSet<string> UnauthorizedAreas { get; init; } = ["US-global", "EU"];

        /// <summary>真正被受理的调用（没有授权的区域不计）。</summary>
        public List<AgentCall> Calls { get; } = [];

        public List<string> AreasAsked { get; } = [];

        public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
            IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
            string? method = null) => throw new NotSupportedException();

        public Task<OpResult<JsonElement>> InvokeInAreaAsync(string platform, int sid, string api, string area,
            IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken)
        {
            AreasAsked.Add(area);
            if (UnauthorizedAreas.Contains(area))
                return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(PlatformAgentApiClient.NoAreaAuthorization));
            Calls.Add(new(platform, sid, api, accessToken.Value, parameters));
            if (Failure is not null)
                return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(Failure));
            using var document = JsonDocument.Parse(_pages.Dequeue());
            return Task.FromResult(OpResults.Ok(document.RootElement.Clone()));
        }
    }
}
