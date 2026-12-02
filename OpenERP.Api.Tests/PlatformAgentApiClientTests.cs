using System.Net;
using System.Text;
using System.Text.Json;
using OpenERP.Api.Erp;
using Xunit;

namespace OpenERP.Api.Tests;

public sealed class PlatformAgentApiClientTests
{
    [Fact]
    public async Task Ozon_response_without_content_is_restored_from_the_json_property_name()
    {
        // Given 旺销王的 Ozon 代理把平台响应的 JSON 文本当成属性名返回，没有 content 字段。
        var client = Create("""{"success":true,"message":"成功","{\"has_next\":false,\"postings\":[]}":"","platform":0}""");

        // When 调用平台接口。
        var result = await client.InvokeJsonAsync("ozon", 1, "/v4/posting/fbs/list", new Dictionary<string, object>(),
            new ErpAccessToken("t"), TestContext.Current.CancellationToken, "post");

        // Then 还原为平台响应对象。
        Assert.False(OpResultAssert.Ok(result).GetProperty("has_next").GetBoolean());
    }

    [Fact]
    public async Task Insufficient_vip_level_is_reported_in_chinese()
    {
        var client = Create("""{"success":false,"message":"_当前 {0} 不支持使用 {1}|VIP 2|_开放高级接口API","novip":true}""");

        var result = await client.InvokeJsonAsync("ozon", 1, "/x", new Dictionary<string, object>(),
            new ErpAccessToken("t"), TestContext.Current.CancellationToken);

        Assert.Contains("会员等级", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task Expired_shop_authorization_is_reported_in_chinese()
    {
        // Given 旺销王对授权失效的店铺返回 success=false（2026-12-01 TemuPop 店铺 1441854 的真实响应，已精简）。
        var client = Create("""{"success":false,"message":"授予授权失效，请重新授权绑定店铺。 \r\n access_token is expired, please contact seller to reauthorize.","content":"{\"success\":false,\"errorCode\":7000007}","platform":40}""");

        // When 调用平台接口。Then 提示授权失效而不是笼统的调用失败。
        var result = await client.InvokeAsync("temupop", 1, "bg.order.list.v2.get", new Dictionary<string, string>(),
            new ErpAccessToken("t"), TestContext.Current.CancellationToken);

        Assert.Equal("该店铺的平台授权已失效，请在旺销王重新授权后重试。", OpResultAssert.Err(result));
    }

    [Fact]
    public async Task The_gateway_area_is_sent_at_the_top_level_of_the_request()
    {
        // Given TemuPop 的订单接口必须用 area 指定区域网关，area 与 sid、api、params 同级。
        var stub = new Stub("""{"success":true,"content":{"ok":true}}""");
        var client = new PlatformAgentApiClient(new HttpClient(stub));

        // When 带区域调用。
        var result = await client.InvokeInAreaAsync("temupop", 5, "bg.order.list.v2.get", "EU",
            new Dictionary<string, string> { ["pageNumber"] = "1" }, new ErpAccessToken("t"), TestContext.Current.CancellationToken);

        // Then 请求体含 area，且返回平台响应。
        Assert.True(OpResultAssert.Ok(result).GetProperty("ok").GetBoolean());
        using var body = JsonDocument.Parse(stub.LastBody!);
        Assert.Equal("EU", body.RootElement.GetProperty("area").GetString());
        Assert.Equal(5, body.RootElement.GetProperty("sid").GetInt32());
        Assert.Equal("1", body.RootElement.GetProperty("params").GetProperty("pageNumber").GetString());
    }

    [Fact]
    public async Task A_shop_without_a_token_for_the_area_is_reported_with_the_stable_message()
    {
        // Given 旺销王对没有该区域授权的店铺返回 shop has no token for this area（2026-12-01 真实响应）。
        var client = Create("""{"success":false,"message":"shop has no token for this area","unformatMessage":"shop has no token for this area"}""");

        var result = await client.InvokeInAreaAsync("temupop", 5, "bg.order.list.v2.get", "US-us",
            new Dictionary<string, string>(), new ErpAccessToken("t"), TestContext.Current.CancellationToken);

        Assert.Equal(PlatformAgentApiClient.NoAreaAuthorization, OpResultAssert.Err(result));
    }

    private static PlatformAgentApiClient Create(string response) => new(new HttpClient(new Stub(response)));

    private sealed class Stub(string response) : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }
}
