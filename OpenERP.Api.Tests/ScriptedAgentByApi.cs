using System.Text.Json;
using OpenERP.Api.Erp;
using OpResult;

namespace OpenERP.Api.Tests;

/// <summary>按平台接口名依次返回预置响应的假平台代理，记录每次调用的店铺、接口与参数；某接口的预置响应用完后使用其兜底响应。</summary>
internal sealed class ScriptedAgentByApi : IPlatformAgentApiClient
{
    private readonly Dictionary<string, Queue<string>> _responses = [];
    private readonly Dictionary<string, string> _fallbacks = [];
    private string? _failure;

    public sealed record Call(string Platform, int Sid, string Api, IReadOnlyDictionary<string, string> Parameters, string? Method);

    public List<Call> Calls { get; } = [];

    public ScriptedAgentByApi Respond(string api, params string[] responses)
    {
        if (!_responses.TryGetValue(api, out var queue))
            _responses[api] = queue = new();
        foreach (var response in responses)
            queue.Enqueue(response);
        return this;
    }

    public ScriptedAgentByApi Otherwise(string api, string response)
    {
        _fallbacks[api] = response;
        return this;
    }

    public ScriptedAgentByApi FailWith(string message)
    {
        _failure = message;
        return this;
    }

    public IEnumerable<Call> CallsTo(string api) => Calls.Where(call => call.Api == api);

    public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
        IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
        string? method = null)
    {
        Calls.Add(new(platform, sid, api, parameters, method));
        if (_failure is not null)
            return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(_failure));
        var json = _responses.TryGetValue(api, out var queue) && queue.Count > 0 ? queue.Dequeue()
            : _fallbacks.TryGetValue(api, out var fallback) ? fallback
            : throw new InvalidOperationException($"没有为接口 {api} 预置响应。");
        using var document = JsonDocument.Parse(json);
        return Task.FromResult(OpResults.Ok(document.RootElement.Clone()));
    }
}

internal sealed class ScriptedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
