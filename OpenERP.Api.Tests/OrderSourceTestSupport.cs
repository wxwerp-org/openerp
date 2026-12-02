using System.Text.Json;
using OpResult;
using OpenERP.Api.Erp;

namespace OpenERP.Api.Tests;

/// <summary>订单来源测试用的固定时钟。</summary>
internal sealed class OrderSourceFixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

internal sealed record OrderSourceCall(string Platform, int Sid, string Api, JsonElement Parameters, string? Method);

/// <summary>按顺序返回预设响应（JSON 文本或失败信息）的平台接口客户端，并记录每次调用。</summary>
internal sealed class OrderSourceFakeAgent : IPlatformAgentApiClient
{
    private readonly Queue<(string? Json, string? Failure)> _responses = new();

    public OrderSourceFakeAgent(params string[] responses)
    {
        foreach (var response in responses)
            _responses.Enqueue((response, null));
    }

    public List<OrderSourceCall> Calls { get; } = [];

    public static OrderSourceFakeAgent Failing(string failure)
    {
        var agent = new OrderSourceFakeAgent();
        agent._responses.Enqueue((null, failure));
        return agent;
    }

    public Task<OpResult<JsonElement>> InvokeAsync(string platform, int sid, string api,
        IReadOnlyDictionary<string, string> parameters, ErpAccessToken accessToken, CancellationToken cancellationToken,
        string? method = null) => throw new NotSupportedException();

    public Task<OpResult<JsonElement>> InvokeJsonAsync(string platform, int sid, string api,
        object parameters, ErpAccessToken accessToken, CancellationToken cancellationToken, string? method = null)
    {
        Calls.Add(new(platform, sid, api, JsonSerializer.SerializeToElement(parameters), method));
        var (json, failure) = _responses.Dequeue();
        if (failure is not null)
            return Task.FromResult<OpResult<JsonElement>>(OpResults.Err(failure));
        // 预设文本写成旺销王的响应外壳 {"content":平台响应}，与真实客户端一样只返回 content。
        using var document = JsonDocument.Parse(json!);
        var root = document.RootElement;
        return Task.FromResult(OpResults.Ok((root.TryGetProperty("content", out var content) ? content : root).Clone()));
    }
}
