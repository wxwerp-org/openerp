using System.Net.Http.Json;
using System.Text.Json;
using OpResult;

namespace OpenERP.Api.Erp;

/// <summary>
/// 旺销王「平台接口」代理：调用方只提供店铺 Sid，店铺的平台授权与应用密钥由旺销王托管，
/// 请求被转发到对应平台的开放 API，响应中的 <c>content</c> 是平台的原始响应。
/// 与 <see cref="IErpClient"/>（旺销王自己的业务接口）分开：这里不关心旺销王的订单、商品结构，只做平台调用。
/// </summary>
public interface IPlatformAgentApiClient
{
    /// <param name="platform">代理平台，对应路径 <c>/open-api/agent/{platform}/invoke</c>，例如 <c>aliexpress</c>。</param>
    /// <param name="sid">旺销王里的店铺编号，须属于当前 AccessToken 所属账号且平台与 <paramref name="platform"/> 一致。</param>
    /// <param name="api">平台开放 API 名称，例如 <c>aliexpress.trade.seller.orderlist.get</c>。</param>
    /// <param name="parameters">平台请求参数；旺销王要求所有值都是字符串，对象类参数需先序列化为 JSON 文本。</param>
    /// <returns>平台的原始响应（旺销王响应里的 <c>content</c>）。</returns>
    Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
        IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
        string? method = null);

    /// <summary>
    /// 参数是嵌套对象的平台（例如 TikTok 的 <c>{"query":{…},"body":{…}}</c>）使用：<paramref name="parameters"/> 原样作为请求的 <c>params</c>。
    /// </summary>
    Task<OpResult<JsonElement>> InvokeJsonAsync(string platform, int sid, string api,
        object parameters, ErpAccessToken accessToken, CancellationToken cancellationToken, string? method = null) =>
        throw new NotSupportedException();

    /// <summary>
    /// 参数分查询串与请求体的平台（Noon 的 POST 分页游标放在查询串）使用：<paramref name="query"/> 作为请求体顶层的 <c>query</c> 发送，
    /// <paramref name="parameters"/> 仍作为 <c>params</c>。
    /// </summary>
    Task<OpResult<JsonElement>> InvokeWithQueryAsync(string platform, int sid, string api, string method,
        object parameters, object query, ErpAccessToken accessToken, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>
    /// 需要指定网关区域的平台（Temu 半托管的订单、物流等接口）使用：<paramref name="area"/> 作为请求体顶层的 <c>area</c> 发送。
    /// 店铺没有该区域授权时返回 <see cref="PlatformAgentApiClient.NoAreaAuthorization"/>。
    /// </summary>
    Task<OpResult<JsonElement>> InvokeInAreaAsync(string platform, int sid, string api, string area,
        IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

public sealed class PlatformAgentApiClient(HttpClient http) : IPlatformAgentApiClient
{
    public const string NoAreaAuthorization = "该店铺没有此区域的平台授权。";

    public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
        IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken ct,
        string? method = null) => InvokeJsonAsync(platform, sid, api, parameters, accessToken, ct, method);

    public Task<OpResult<JsonElement>> InvokeJsonAsync(string platform, int sid, string api,
        object parameters, ErpAccessToken accessToken, CancellationToken ct, string? method = null) =>
        SendAsync(platform, sid, api, parameters, accessToken, ct, method, null);

    public Task<OpResult<JsonElement>> InvokeWithQueryAsync(string platform, int sid, string api, string method,
        object parameters, object query, ErpAccessToken accessToken, CancellationToken ct) =>
        SendAsync(platform, sid, api, parameters, accessToken, ct, method, null, query);

    public Task<OpResult<JsonElement>> InvokeInAreaAsync(string platform, int sid, string api, string area,
        IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken ct) =>
        SendAsync(platform, sid, api, parameters, accessToken, ct, null, area);

    private async Task<OpResult<JsonElement>> SendAsync(string platform, int sid, string api,
        object parameters, ErpAccessToken accessToken, CancellationToken ct, string? method, string? area,
        object? query = null)
    {
        if (accessToken.Value.Length == 0)
            return OpResults.Err("尚未配置私有 ERP AccessToken。");
        if (platform.Length == 0 || platform.Any(character => !char.IsAsciiLetterOrDigit(character)))
            return OpResults.Err("平台名称格式不正确。");

        if (accessToken.Value.Contains('\r') || accessToken.Value.Contains('\n'))
            return OpResults.Err("ERP AccessToken 配置格式不正确。");

        var body = new Dictionary<string, object> { ["sid"] = sid, ["api"] = api, ["params"] = parameters };
        if (!string.IsNullOrEmpty(method))
            body["method"] = method;
        if (!string.IsNullOrEmpty(area))
            body["area"] = area;
        if (query is not null)
            body["query"] = query;

        try
        {
            // 上游网关偶发 502/503/504（大批量读取时常见）：幂等的读取请求最多重试 2 次。
            HttpResponseMessage response;
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{accessToken.BaseUrl}/open-api/agent/{platform}/invoke");
                if (!request.Headers.TryAddWithoutValidation("AccessToken", accessToken.Value))
                    return OpResults.Err("ERP AccessToken 配置格式不正确。");
                request.Content = JsonContent.Create(body);
                response = await http.SendAsync(request, ct);
                if (attempt >= 2 || response.StatusCode is not (System.Net.HttpStatusCode.BadGateway
                        or System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.GatewayTimeout))
                    break;

                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct);
            }

            using var _ = response;
            if (!response.IsSuccessStatusCode)
                return OpResults.Err($"ERP 平台接口返回 HTTP {(int)response.StatusCode}，请检查凭证权限及服务状态。");

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success) ||
                success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return OpResults.Err("ERP 平台接口未返回有效的业务结果。");

            if (!success.GetBoolean())
            {
                // 不透传上游原始响应，防止把凭证或内部信息带到浏览器。
                var message = root.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString() : null;
                return OpResults.Err(message switch
                {
                    "AccessToken invalid" or "AccessToken disabled" or "AccessToken expired" or "AccessToken is empty"
                        => "ERP AccessToken 无效、停用或过期，请在系统设置中检查。",
                    "AccessToken scope denied" => "ERP AccessToken 没有平台接口的访问权限。",
                    "Shop not found or not accessible" => "旺销王中找不到该店铺，或当前账号无权访问。",
                    "Shop platform does not match agent API" => "该店铺的平台与所调用的平台接口不一致。",
                    not null when message.Contains("VIP", StringComparison.Ordinal) && message.Contains("开放高级接口API", StringComparison.Ordinal)
                        => "该旺销王账号的会员等级不支持开放高级接口（平台接口），请升级套餐后重试。",
                    not null when message.Contains("授权失效", StringComparison.Ordinal)
                        => "该店铺的平台授权已失效，请在旺销王重新授权后重试。",
                    "shop has no token for this area" => NoAreaAuthorization,
                    "Shop token not found" => "该店铺尚未在旺销王完成平台授权。",
                    "sid invalid" => "店铺编号不正确。",
                    _ => "旺销王平台接口调用失败，请检查 Token 权限、账号额度及店铺授权。"
                });
            }

            if (root.TryGetProperty("content", out var content))
                return content.Clone();

            // 旺销王的 Ozon 代理没有 content 字段，而是把平台响应的 JSON 文本当成属性名返回，这里还原成 content。
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name.StartsWith('{') || property.Name.StartsWith('['))
                {
                    using var embedded = JsonDocument.Parse(property.Name);
                    return embedded.RootElement.Clone();
                }
            }

            return OpResults.Err("ERP 平台接口未返回平台响应。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return OpResults.Err("ERP 平台接口请求超时，请重试。");
        }
        catch (Polly.Timeout.TimeoutRejectedException)
        {
            return OpResults.Err("ERP 平台接口请求超时，请重试。");
        }
        catch (HttpRequestException)
        {
            return OpResults.Err("无法连接私有 ERP，请检查网络后重试。");
        }
        catch (JsonException)
        {
            return OpResults.Err("ERP 平台接口返回了无法解析的响应。");
        }
    }
}
