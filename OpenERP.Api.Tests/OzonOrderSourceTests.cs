using System.Text.Json;
using OpResult;
using OpenERP.Api.Erp;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;
using Xunit.Sdk;

namespace OpenERP.Api.Tests;

public sealed class OzonOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(2987956, OzonOrderSource.PlatformName, "测试店铺");

    [Fact]
    public async Task Postings_are_read_with_the_cursor_and_mapped_to_snapshots()
    {
        // Given 两页货件：第一页带游标且 has_next=true，第二页是最后一页。
        var agent = new FakeAgent(
            """{"has_next":true,"cursor":"next","postings":[{"posting_number":"100-0001-1","order_number":"100-0001","status":"awaiting_deliver","substatus":"posting_registered","in_process_at":"2026-11-23T14:38:42Z","delivery_schema":"fbs","tracking_number":"LZ1","delivery_method":{"name":"China Post","warehouse":"WH1"},"customer":{"name":"Buyer","address":{"country":"Беларусь"}},"products":[{"offer_id":"SKU-A","sku":6086631098,"name":"Toothbrush","quantity":2,"price":{"amount":"3","currency":"CNY"}}]}]}""",
            """{"has_next":false,"cursor":"","postings":[{"posting_number":"100-0002-1","status":"delivered","products":[{"offer_id":"SKU-B","sku":1,"quantity":1,"price":{"amount":"5.5","currency":"CNY"}}]},{"order_number":"x"}]}""");
        var source = new OzonOrderSource(agent, new TestErpTokenStore("test-token"), new FixedTime(DateTimeOffset.Parse("2026-11-27T00:00:00Z")));

        // When 读取店铺订单。
        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 带游标读取两页，缺货件号的记录被跳过，其余映射为统一快照。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(3, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少货件号"]);
        Assert.Equal(["ozon", "ozon"], agent.Calls.Select(call => call.Platform));
        Assert.All(agent.Calls, call => Assert.Equal("/v4/posting/fbs/list", call.Api));
        Assert.False(JsonSerializer.SerializeToElement(agent.Calls[0].Parameters).TryGetProperty("cursor", out _));
        Assert.Equal("next", JsonSerializer.SerializeToElement(agent.Calls[1].Parameters).GetProperty("cursor").GetString());

        var first = batch.Orders[0];
        Assert.Equal("Ozon:2987956:100-0001-1", first.ErpId);
        Assert.Equal("awaiting_deliver", first.Status);
        Assert.Equal(new OrderTimeValue("2026-11-23T14:38:42Z", "Ozon"), first.Times.Created);
        Assert.Equal("China Post", first.Logistics);
        Assert.Equal("Buyer", first.Buyer);
        Assert.Equal(6m, first.TotalAmount);
        Assert.Equal("CNY", first.TotalCurrency);
        var line = Assert.Single(first.Lines);
        Assert.Equal("SKU-A", line.SkuCode);
        Assert.Equal("6086631098", line.SkuId);
        Assert.Equal(2, line.Quantity);
    }

    [Fact]
    public async Task A_failed_agent_call_fails_the_whole_read()
    {
        var agent = new FakeAgent(failure: "ERP 平台接口请求超时，请重试。");
        var source = new OzonOrderSource(agent, new TestErpTokenStore("test-token"), TimeProvider.System);

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.NotEmpty(OpResultAssert.Err(result));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record Call(string Platform, string Api, object Parameters);

    private sealed class FakeAgent : IPlatformAgentApiClient
    {
        private readonly Queue<string> _pages;
        private readonly string? _failure;

        public FakeAgent(params string[] pages) => _pages = new(pages);

        public FakeAgent(string failure) => (_pages, _failure) = (new(), failure);

        public List<Call> Calls { get; } = [];

        public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
            IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
            string? method = null) => throw new NotSupportedException();

        public Task<OpResult<JsonElement>> InvokeJsonAsync(string platform, int sid, string api,
            object parameters, ErpAccessToken accessToken, CancellationToken cancellationToken, string? method = null)
        {
            Calls.Add(new(platform, api, parameters));
            if (_failure is not null)
                return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(_failure));
            using var document = JsonDocument.Parse(_pages.Dequeue());
            return Task.FromResult(OpResults.Ok(document.RootElement.Clone()));
        }
    }
}
