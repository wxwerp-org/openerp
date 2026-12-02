using OpResult;
using OpenERP.Api.Orders;
using OpenERP.Api.Orders.Sources;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class VoghionOrderSourceTests
{
    private static readonly PlatformShopRef Shop = new(2100002, VoghionOrderSource.PlatformName, "测试店铺");

    private const string Empty = """{"content":{"success":true,"rtn_code":"0000","rtn_msg":"success","data":[]}}""";

    private static string[] Responses(params (int Index, string Body)[] filled)
    {
        var responses = Enumerable.Repeat(Empty, 7).ToArray();
        foreach (var (index, body) in filled)
            responses[index] = body;
        return responses;
    }

    [Fact]
    public async Task Detail_rows_are_grouped_by_order_across_statuses_and_mapped_to_snapshots()
    {
        // Given 待发货下有主单 A 的两行明细和缺少订单号的一行，已发货下有主单 B（data 多包了一层 data）。
        var agent = new OrderSourceFakeAgent(Responses(
            (0, """
                {"content":{"success":true,"rtn_code":"0000","rtn_msg":"success","data":[
                  {"orderId":"A100","orderDetailId":"D1","orderStatus":10,"goodsId":1001,"skuId":2001,"shopSkuId":"SKU-A","shopGoodsId":"G-A","goodsName":"Dress","num":2,"price":9.5,"settlePrice":19,"currency":"USD","paySuccessTime":"2026-11-20 10:11:12","confirmTime":"2026-11-20 10:20:00","deliveryDeadline":"2026-11-25 00:00:00","recipientName":"Anna","recipientAddress":"Somewhere 1"},
                  {"orderId":"A100","orderDetailId":"D2","orderStatus":10,"goodsId":1002,"skuId":2002,"shopSkuId":"SKU-B","goodsName":"Hat","num":1,"price":5,"settlePrice":5,"currency":"USD"},
                  {"orderDetailId":"D3","num":1}]}}
                """),
            (1, """{"content":{"success":true,"rtn_code":"0000","data":{"data":[{"orderId":"B200","orderDetailId":"D4","orderStatus":20,"goodsId":1003,"num":1,"price":3,"settlePrice":3,"currency":"USD","paySuccessTime":"2026-11-21 08:00:00"}]}}}"""),
            (4, """{"content":{"success":true,"rtn_code":"0000","data":[{"orderId":"C300","orderDetailId":"D5","orderStatus":50,"goodsId":1004,"price":3,"settlePrice":3}]}}""")));
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        // When 读取店铺订单。
        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 按 7 个状态各请求一次；同主单的明细合并成订单，缺订单号的明细和缺数量的订单被跳过。
        var batch = OpResultAssert.Ok(result);
        Assert.Equal(4, batch.Total);
        Assert.Equal(2, batch.Orders.Count);
        Assert.Equal(1, batch.SkipReasons["列表缺少订单号"]);
        Assert.Equal(1, batch.SkipReasons["商品数量格式不正确"]);

        Assert.Equal(7, agent.Calls.Count);
        Assert.Equal([10, 20, 30, 40, 50, 60, 70], agent.Calls.Select(call => call.Parameters.GetProperty("status").GetInt32()));
        Assert.All(agent.Calls, call =>
        {
            Assert.Equal("voghion", call.Platform);
            Assert.Equal("/order/orderList", call.Api);
            Assert.Equal("post", call.Method);
            Assert.Equal(Shop.Sid, call.Sid);
            Assert.False(string.IsNullOrEmpty(call.Parameters.GetProperty("operator").GetString()));
        });

        var first = batch.Orders[0];
        Assert.Equal("Voghion:2100002:A100", first.ErpId);
        Assert.Equal("A100", first.OrderNumber);
        Assert.Equal("待发货", first.Status);
        Assert.Equal("10", first.PlatformOrders[0].StatusCode);
        Assert.Equal("Anna", first.Buyer);
        Assert.Equal(24m, first.TotalAmount);
        Assert.Equal("USD", first.TotalCurrency);
        Assert.Equal(new OrderTimeValue("2026-11-20 10:11:12", "Voghion"), first.Times.Paid);
        Assert.Contains("分配成功时间", first.Details);
        Assert.Equal(2, first.Lines.Count);
        var line = first.Lines[0];
        Assert.Equal("1001", line.ProductId);
        Assert.Equal("2001", line.SkuId);
        Assert.Equal("SKU-A", line.SkuCode);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(9.5m, line.UnitPrice);
        Assert.Equal("Dress", line.Name);

        Assert.Equal("B200", batch.Orders[1].OrderNumber);
        Assert.Equal("已发货", batch.Orders[1].Status);
    }

    [Fact]
    public async Task The_same_detail_returned_twice_is_counted_once()
    {
        // Given 平台在两个状态下都返回了同一明细。
        var row = """{"orderId":"A1","orderDetailId":"D1","orderStatus":10,"num":1,"price":1,"settlePrice":1,"currency":"USD"}""";
        var body = """{"content":{"success":true,"rtn_code":"0000","data":[""" + row + "]}}";
        var agent = new OrderSourceFakeAgent(Responses((0, body), (1, body)));
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        var batch = OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(1, batch.Total);
        Assert.Single(Assert.Single(batch.Orders).Lines);
    }

    [Fact]
    public async Task Empty_results_return_an_empty_batch()
    {
        var agent = new OrderSourceFakeAgent(Responses());
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        var batch = OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal(0, batch.Total);
        Assert.Empty(batch.Orders);
        Assert.Empty(batch.SkipReasons);
        Assert.Equal(7, agent.Calls.Count);
    }

    [Fact]
    public async Task A_platform_error_code_fails_the_whole_read()
    {
        // Given 平台返回非 0000 的 rtn_code。
        var agent = new OrderSourceFakeAgent("""{"content":{"success":false,"rtn_code":"1001","rtn_msg":"operator is required"}}""");
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        // Then 整个读取失败，并带上平台的错误信息。
        Assert.Contains("operator is required", OpResultAssert.Err(result));
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_response_without_data_fails_the_whole_read()
    {
        var agent = new OrderSourceFakeAgent("""{"content":{"success":true,"rtn_code":"0000"}}""");
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        Assert.NotEmpty(OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task An_unknown_status_code_is_kept_as_the_status_text()
    {
        var agent = new OrderSourceFakeAgent(Responses(
            (0, """{"content":{"success":true,"rtn_code":"0000","data":[{"orderId":"A1","orderDetailId":"D1","orderStatus":99,"num":1}]}}""")));
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        var batch = OpResultAssert.Ok(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken));

        Assert.Equal("99", Assert.Single(batch.Orders).Status);
    }

    [Fact]
    public async Task An_expired_shop_authorization_is_reported_with_a_reauthorization_hint()
    {
        var agent = OrderSourceFakeAgent.Failing("该店铺的平台授权已失效，请在旺销王重新授权后重试。");
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        var result = await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken);

        Assert.Contains("重新授权", OpResultAssert.Err(result));
        Assert.Single(agent.Calls);
    }

    [Fact]
    public async Task A_platform_authorization_error_is_reported_with_a_reauthorization_hint()
    {
        var agent = new OrderSourceFakeAgent("""{"content":{"success":false,"rtn_code":"401","rtn_msg":"Unauthorized"}}""");
        var source = new VoghionOrderSource(agent, new TestErpTokenStore("test-token"));

        Assert.Contains("重新授权", OpResultAssert.Err(await source.ReadOrdersAsync(Shop, null, TestContext.Current.CancellationToken)));
    }
}
