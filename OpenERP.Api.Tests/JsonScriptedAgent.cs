using System.Text.Json;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Tests;

/// <summary>
/// 按平台接口名依次返回预置响应的假平台代理，覆盖嵌套对象参数（<c>InvokeJsonAsync</c>）和带查询串的调用（<c>InvokeWithQueryAsync</c>），
/// 记录每次调用的店铺、接口、请求方法、参数与查询串；预置响应是 JSON 文本或字符串内容（用 <see cref="Embedded"/> 包成 JSON 字符串）。
/// </summary>
internal sealed class JsonScriptedAgent : IPlatformAgentApiClient
{
    private readonly Dictionary<string, Queue<string>> _responses = [];
    private readonly Dictionary<string, string> _failures = [];
    private string? _failure;

    public sealed record Call(string Platform, int Sid, string Api, string? Method, JsonElement Parameters, JsonElement? Query);

    public List<Call> Calls { get; } = [];

    public JsonScriptedAgent Respond(string api, params string[] responses)
    {
        if (!_responses.TryGetValue(api, out var queue))
            _responses[api] = queue = new();
        foreach (var response in responses)
            queue.Enqueue(response);
        return this;
    }

    /// <summary>该接口的调用失败（例如平台授权失效、超时）。</summary>
    public JsonScriptedAgent FailApi(string api, string message)
    {
        _failures[api] = message;
        return this;
    }

    public JsonScriptedAgent FailWith(string message)
    {
        _failure = message;
        return this;
    }

    public IEnumerable<Call> CallsTo(string api) => Calls.Where(call => call.Api == api);

    /// <summary>把平台响应文本包成 JSON 字符串内容，模拟旺销王把 content 作为 JSON 文本返回。</summary>
    public static string Embedded(string json) => JsonSerializer.Serialize(json);

    public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
        IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
        string? method = null) => throw new NotSupportedException();

    public Task<OpResult<JsonElement>> InvokeJsonAsync(string platform, int sid, string api,
        object parameters, ErpAccessToken accessToken, CancellationToken cancellationToken, string? method = null) =>
        Handle(platform, sid, api, method, parameters, null);

    public Task<OpResult<JsonElement>> InvokeWithQueryAsync(string platform, int sid, string api, string method,
        object parameters, object query, ErpAccessToken accessToken, CancellationToken cancellationToken) =>
        Handle(platform, sid, api, method, parameters, query);

    private Task<OpResult<JsonElement>> Handle(string platform, int sid, string api, string? method, object parameters, object? query)
    {
        Calls.Add(new(platform, sid, api, method, JsonSerializer.SerializeToElement(parameters),
            query is null ? null : JsonSerializer.SerializeToElement(query)));
        if (_failure is not null)
            return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(_failure));
        if (_failures.TryGetValue(api, out var failure))
            return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(failure));
        var json = _responses.TryGetValue(api, out var queue) && queue.Count > 0
            ? queue.Dequeue()
            : throw new InvalidOperationException($"没有为接口 {api} 预置响应。");
        using var document = JsonDocument.Parse(json);
        return Task.FromResult(OpResults.Ok(document.RootElement.Clone()));
    }
}
