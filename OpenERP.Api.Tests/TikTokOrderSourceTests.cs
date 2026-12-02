using System.Text.Json;
using OpResult;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;
using Xunit.Sdk;

namespace OpenERP.Api.Tests;

public sealed class TikTokOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(1272230, TikTokOrderSource.PlatformName, "测试店铺");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-27T00:00:00Z");

    [Fact]
    public async Task Orders_are_read_with_the_page_token_and_mapped_to_snapshots()
    {
        // Given 两页订单：第一页带 next_page_token，第二页是最后一页；第一单有两件同 SKU 商品和一件另一 SKU。
        var agent = new FakeAgent(
            """
            {"code":0,"message":"Success","data":{"total_count":4,"next_page_token":"tok2","orders":[
              {"id":"5770001","status":"AWAITING_SHIPMENT","create_time":1795000000,"paid_time":1795000100,"update_time":1795000200,"rts_time":1795000300,
               "user_id":"u1","fulfillment_type":"FULFILLMENT_BY_SELLER","shipping_provider":"J&T","delivery_option_name":"Standard","tracking_number":"TN1",
               "payment_method_name":"CCDC","buyer_message":"hi","recipient_address":{"name":"Buyer A"},
               "payment":{"currency":"USD","total_amount":"25.50"},
               "line_items":[
                 {"id":"l1","product_id":"p1","sku_id":"s1","seller_sku":"SKU-A","product_name":"Toothbrush","sku_name":"Blue","sku_image":"https://img/a.jpg","sale_price":"10.00","currency":"USD","display_status":"AWAITING_SHIPMENT","package_status":"PROCESSING"},
                 {"id":"l2","product_id":"p1","sku_id":"s1","seller_sku":"SKU-A","product_name":"Toothbrush","sale_price":"10.00","currency":"USD"},
                 {"id":"l3","product_id":"p2","sku_id":"s2","seller_sku":"SKU-B","product_name":"Cup","sale_price":"5.50","currency":"USD"}]}]}}
            """,
            """
            {"code":0,"data":{"total_count":4,"next_page_token":"","orders":[
              {"id":"5770002","status":"COMPLETED","line_items":[{"id":"l4","sku_id":"s3","seller_sku":"SKU-C","sale_price":"3"}]},
              {"status":"CANCELLED","line_items":[{"id":"l5","sku_id":"s4"}]},
              {"id":"5770004","status":"UNPAID","line_items":[]}]}}
            """);
        var source = new TikTokOrderSource(agent, new TestErpTokenStore("test-token"), new FixedTime(Now));

        // When 读取店铺订单。
        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 带 page_token 读取两页，缺订单号和缺商品行的订单被跳过，其余映射为统一快照。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(4, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["列表缺少商品行"]);

        Assert.Equal(["tiktok", "tiktok"], agent.Calls.Select(call => call.Platform));
        Assert.All(agent.Calls, call =>
        {
            Assert.Equal("/order/202309/orders/search", call.Api);
            Assert.Equal("post", call.Method);
            Assert.Equal(Shop.Sid, call.Sid);
        });
        var firstQuery = JsonSerializer.SerializeToElement(agent.Calls[0].Parameters).GetProperty("query");
        Assert.False(firstQuery.TryGetProperty("page_token", out _));
        Assert.Equal(100, firstQuery.GetProperty("page_size").GetInt32());
        var secondQuery = JsonSerializer.SerializeToElement(agent.Calls[1].Parameters).GetProperty("query");
        Assert.Equal("tok2", secondQuery.GetProperty("page_token").GetString());
        var body = JsonSerializer.SerializeToElement(agent.Calls[0].Parameters).GetProperty("body");
        Assert.Equal(Now.ToUnixTimeSeconds(), body.GetProperty("create_time_lt").GetInt64());
        Assert.Equal(Now.AddDays(-90).ToUnixTimeSeconds(), body.GetProperty("create_time_ge").GetInt64());

        var first = batch.Orders[0];
        Assert.Equal("TikTok:1272230:5770001", first.ErpId);
        Assert.Equal("5770001", first.OrderNumber);
        Assert.Equal("AWAITING_SHIPMENT", first.Status);
        Assert.Equal(new OrderTimeValue("1795000000", "TikTok"), first.Times.Created);
        Assert.Equal(new OrderTimeValue("1795000100", "TikTok"), first.Times.Paid);
        Assert.Equal(new OrderTimeValue("1795000300", "TikTok"), first.Times.Dispatched);
        Assert.Equal("Buyer A", first.Buyer);
        Assert.Equal(25.5m, first.TotalAmount);
        Assert.Equal("USD", first.TotalCurrency);
        Assert.Equal("J&T", first.Logistics);
        Assert.Equal(2, first.Lines.Count);
        var merged = first.Lines[0];
        Assert.Equal("SKU-A", merged.SkuCode);
        Assert.Equal("s1", merged.SkuId);
        Assert.Equal("p1", merged.ProductId);
        Assert.Equal(2, merged.Quantity);
        Assert.Equal(10m, merged.UnitPrice);
        Assert.Equal("Blue", merged.Specs);
        Assert.Equal(1, first.Lines[1].Quantity);
        Assert.Contains("买家留言", first.Details);

        Assert.Equal("TikTok:1272230:5770002", batch.Orders[1].ErpId);
        Assert.Null(batch.Orders[1].Times.Paid);
    }

    [Fact]
    public async Task An_empty_result_returns_an_empty_batch()
    {
        // Given 平台没有符合条件的订单。
        var agent = new FakeAgent("""{"code":0,"data":{"total_count":0,"orders":[]}}""");
        var source = new TikTokOrderSource(agent, new TestErpTokenStore("test-token"), new FixedTime(Now));

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 只请求一次，得到空批次。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_platform_response_given_as_json_text_is_parsed()
    {
        // Given 旺销王把平台响应作为 JSON 文本返回。
        var inner = """{"code":0,"data":{"orders":[{"id":"1","status":"COMPLETED","line_items":[{"sku_id":"s"}]}]}}""";
        var agent = new FakeAgent(JsonSerializer.Serialize(inner));
        var source = new TikTokOrderSource(agent, new TestErpTokenStore("test-token"), new FixedTime(Now));

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Single(OpResultAssert.Ok(result).Orders);
    }

    [Fact]
    public async Task A_platform_error_code_fails_the_whole_read()
    {
        // Given 平台返回非 0 的错误码（例如缺少 shop_cipher）。
        var agent = new FakeAgent("""{"code":106013,"message":"Missing identifier. The 'shop_cipher' query parameter is required."}""");
        var source = new TikTokOrderSource(agent, new TestErpTokenStore("test-token"), new FixedTime(Now));

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 整个读取失败，并带上平台的错误信息。
        Assert.Contains("shop_cipher", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task A_response_without_data_fails_the_whole_read()
    {
        var agent = new FakeAgent("""{"code":0}""");
        var source = new TikTokOrderSource(agent, new TestErpTokenStore("test-token"), new FixedTime(Now));

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.NotEmpty(OpResultAssert.Err(result));
    }

    [Fact]
    public async Task A_failed_agent_call_fails_the_whole_read()
    {
        var agent = FakeAgent.Failing("ERP 平台接口请求超时，请重试。");
        var source = new TikTokOrderSource(agent, new TestErpTokenStore("test-token"), TimeProvider.System);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Equal("ERP 平台接口请求超时，请重试。", OpResultAssert.Err(result));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record Call(string Platform, int Sid, string Api, object Parameters, string? Method);

    private sealed class FakeAgent : IPlatformAgentApiClient
    {
        private readonly Queue<string> _pages;
        private readonly string? _failure;

        public FakeAgent(params string[] pages) => _pages = new(pages);

        private FakeAgent(string failure, bool _) => (_pages, _failure) = (new(), failure);

        public static FakeAgent Failing(string failure) => new(failure, true);

        public List<Call> Calls { get; } = [];

        public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
            IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
            string? method = null) => throw new NotSupportedException();

        public Task<OpResult<JsonElement>> InvokeJsonAsync(string platform, int sid, string api,
            object parameters, ErpAccessToken accessToken, CancellationToken cancellationToken, string? method = null)
        {
            Calls.Add(new(platform, sid, api, parameters, method));
            if (_failure is not null)
                return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(_failure));
            using var document = JsonDocument.Parse(_pages.Dequeue());
            return Task.FromResult(OpResults.Ok(document.RootElement.Clone()));
        }
    }
}
