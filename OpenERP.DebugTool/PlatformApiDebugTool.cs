using System.Net.Http.Json;
using System.Text.Json;

namespace OpenERP.DebugTool;

/// <summary>
/// 直接调用旺销王「平台接口」（<c>/open-api/agent/{平台}/invoke</c>）并原样打印响应，用来快速查看平台真实返回。
/// 不经过 PlatformAgentApiClient，因此能看到旺销王的原始 message（客户端会把它改写成通用提示）。
/// <code>
/// --accesstoken xxx            旺销王 AccessToken（或环境变量 OPENERP_DEBUG_TOKEN）
/// --platform temu              代理平台，如 temu / temupop / temulocal / aliexpress / ozon / tiktok
/// --sid 2915917                旺销王店铺 Sid
/// --api bg.purchaseorderv2.get 平台 API 名
/// --param pageNo=1             平台参数，可重复（值都是字符串）
/// --params '{"query":{...}}'   整体参数 JSON（嵌套对象时用，如 TikTok）；--params-file 从文件读
/// --method GET                 平台请求方法（可选）
/// --base-url https://...       上游地址，默认公共版
/// --max 4000                   响应最多打印多少字符，默认 4000，0 表示不截断
/// --out 路径                   把完整响应写入文件
/// </code>
/// </summary>
public static class PlatformApiDebugTool
{
    private const string DefaultBaseUrl = "https://v3-api.wxwerp.com";

    public static async Task<bool> RunAsync(DebugArgs args)
    {
        var token = args.Token;
        var platform = args.Get("platform");
        var api = args.Get("api");
        if (string.IsNullOrEmpty(token) || platform is null || api is null || !int.TryParse(args.Get("sid"), out var sid))
        {
            Console.WriteLine("必填：--accesstoken、--platform、--sid、--api。例：--accesstoken xxx --platform temu --sid 123 --api bg.purchaseorderv2.get --param pageNo=1 --param pageSize=5");
            return false;
        }

        var parameters = ReadParameters(args);
        var body = new Dictionary<string, object?> { ["sid"] = sid, ["api"] = api, ["params"] = parameters };
        if (args.Get("method") is { } method)
            body["method"] = method;

        var url = $"{(args.Get("base-url") ?? DefaultBaseUrl).TrimEnd('/')}/open-api/agent/{platform.ToLowerInvariant()}/invoke";
        args.Print($"POST {url}");
        args.Print($"token=***({token.Length}位) sid={sid} api={api}");
        args.Print($"params={JsonSerializer.Serialize(parameters)}");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("AccessToken", token);
        var started = DateTime.UtcNow;
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        args.Print($"HTTP {(int)response.StatusCode}，{(DateTime.UtcNow - started).TotalMilliseconds:0}ms，{text.Length} 字符");

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            args.Print(text);
            return false;
        }

        var success = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("success", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in root.EnumerateObject().Where(property => property.Name != "content"))
                args.Print($"{property.Name}: {property.Value.ToString().Replace("\r\n", " ").Replace('\n', ' ')}");
            if (root.TryGetProperty("content", out var content))
                root = content.ValueKind == JsonValueKind.String && TryParse(content.GetString(), out var inner) ? inner : content;
        }

        var pretty = JsonSerializer.Serialize(root, Json.Pretty);
        if (args.Get("out") is { } path)
        {
            await File.WriteAllTextAsync(path, args.Redact(pretty));
            args.Print($"完整响应已写入 {path}");
        }

        var max = int.TryParse(args.Get("max"), out var parsed) ? parsed : 4000;
        args.Print("content:");
        args.Print(max > 0 && pretty.Length > max ? pretty[..max] + $"\n…(已截断，共 {pretty.Length} 字符，--max 0 看全部)" : pretty);
        return response.IsSuccessStatusCode && success;
    }

    private static object ReadParameters(DebugArgs args)
    {
        if (args.Get("params-file") is { } file)
            return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file));
        if (args.Get("params") is { } json)
            return JsonSerializer.Deserialize<JsonElement>(json);

        var map = new Dictionary<string, string>();
        foreach (var pair in args.GetAll("param"))
        {
            var index = pair.IndexOf('=');
            if (index <= 0)
                throw new ArgumentException($"--param 需要 key=value 形式：{pair}");
            map[pair[..index]] = pair[(index + 1)..];
        }

        return map;
    }

    private static bool TryParse(string? text, out JsonElement element)
    {
        try
        {
            element = JsonDocument.Parse(text ?? "").RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }
}
