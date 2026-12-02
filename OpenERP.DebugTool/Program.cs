using System.Text.Json;
using OpenERP.DebugTool;

// 用法：dotnet run --project OpenERP.DebugTool -- --debuger <工具名> [参数…]
// 工具：PlatformApiDebugTool（直接调旺销王平台接口）、ReflectionDebugTool（反射调用 OpenERP.Api 里任意公开类的方法）。
// 令牌用 --accesstoken 传，只在进程内使用，输出里脱敏，不入库、不需要登录或在系统里绑定。

var arguments = new DebugArgs(args);
var tools = new Dictionary<string, Func<DebugArgs, Task<bool>>>(StringComparer.OrdinalIgnoreCase)
{
    [nameof(PlatformApiDebugTool)] = PlatformApiDebugTool.RunAsync,
    [nameof(ReflectionDebugTool)] = ReflectionDebugTool.RunAsync
};

var name = arguments.Get("debuger") ?? "";
if (!tools.TryGetValue(name, out var run))
{
    Console.WriteLine($"未知工具 '{name}'。可用：{string.Join("、", tools.Keys)}");
    Console.WriteLine("TEST_FAIL");
    return 2;
}

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine($"========== {name} ==========");
bool passed;
try
{
    passed = await run(arguments);
}
catch (Exception exception)
{
    Console.WriteLine($"未处理异常：{arguments.Redact(exception.Message)}");
    passed = false;
}

Console.WriteLine(passed ? "TEST_PASS" : "TEST_FAIL");
return passed ? 0 : 1;

namespace OpenERP.DebugTool
{
    /// <summary>命令行参数：<c>--key value</c> 或开关 <c>--flag</c>，同名可重复（如多个 <c>--param</c>）。</summary>
    public sealed class DebugArgs
    {
        private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);

        public DebugArgs(string[] args)
        {
            for (var index = 0; index < args.Length; index++)
            {
                if (!args[index].StartsWith("--", StringComparison.Ordinal))
                    continue;
                var key = args[index][2..];
                var value = index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal) ? args[++index] : "true";
                if (!_values.TryGetValue(key, out var list))
                    _values[key] = list = [];
                list.Add(value);
            }
        }

        public string? Get(params string[] names) =>
            names.Select(name => _values.GetValueOrDefault(name)?.LastOrDefault()).FirstOrDefault(value => value is not null);

        public IReadOnlyList<string> GetAll(string name) => _values.GetValueOrDefault(name) ?? [];

        public bool Flag(string name) => Get(name) is "true" or "1";

        /// <summary>令牌：<c>--accesstoken</c>，其次环境变量 <c>OPENERP_DEBUG_TOKEN</c>。</summary>
        public string? Token => (Get("accesstoken", "token") ?? Environment.GetEnvironmentVariable("OPENERP_DEBUG_TOKEN"))?.Trim();

        public string Redact(string text) => string.IsNullOrEmpty(Token) ? text : text.Replace(Token, "***", StringComparison.Ordinal);

        public void Print(string text) => Console.WriteLine(Redact(text));
    }

    public static class Json
    {
        public static readonly JsonSerializerOptions Pretty = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
    }
}
