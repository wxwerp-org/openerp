using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenERP.Api.Erp;

namespace OpenERP.DebugTool;

/// <summary>
/// 反射调用 OpenERP.Api / OpenERP.Core 里任意公开类的方法，不用登录、不用写测试类。
/// 类的构造参数自动从内置服务里解析（HttpClient、TimeProvider、IPlatformAgentApiClient、IErpClient、IErpTokenStore、ILogger），
/// 方法参数按 <c>--args</c> 的 JSON 数组依次反序列化；CancellationToken 与 <c>ErpAccessToken</c> 自动注入。
/// <code>
/// --list [关键字]                      列出匹配的公开类型及其公开方法
/// --type TemuOrderSource               类名（简单名或全名；接口名会找唯一的实现类）
/// --method ReadOrdersAsync             方法名
/// --args '[{"sid":2915917,"platform":"Temu","name":"店"}]'   参数 JSON 数组（--args-file 从文件读）
/// --accesstoken xxx                    旺销王 AccessToken（用到令牌的类必填）
/// --max 6000                           结果最多打印字符数，0 不截断
/// </code>
/// 例：<c>--type TemuOrderSource --method ReadOrdersAsync --args '[{"Sid":2915917,"Platform":"Temu","Name":"x"},null]'</c>
/// 返回 OpResult 时，失败打印错误并判定 TEST_FAIL，成功打印 Value。
/// </summary>
public static class ReflectionDebugTool
{
    private static readonly Assembly[] Assemblies =
    [
        typeof(IErpClient).Assembly,
        typeof(OpResult.OpResults).Assembly
    ];

    public static async Task<bool> RunAsync(DebugArgs args)
    {
        if (args.Get("list") is { } filter)
            return List(filter == "true" ? "" : filter);

        var typeName = args.Get("type");
        var methodName = args.Get("method");
        if (typeName is null || methodName is null)
        {
            Console.WriteLine("用法：--list [关键字]，或 --type 类名 --method 方法名 [--args '[json…]'] [--accesstoken xxx]");
            return false;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        var services = new Services(http, args.Token);
        var type = FindType(typeName);
        var jsonArgs = ReadArgs(args);
        var instance = type.IsAbstract && type.IsSealed ? null : services.Create(type);

        var candidates = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(method => string.Equals(method.Name, methodName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0)
            throw new MissingMethodException($"{type.Name} 没有公开方法 {methodName}。--list {type.Name} 可查看。");

        var method = candidates.OrderBy(candidate => Math.Abs(UserParameters(candidate, services).Count - jsonArgs.Count)).First();
        var values = Bind(method, jsonArgs, services, args.Token);
        args.Print($"{type.FullName}.{method.Name}({string.Join(", ", method.GetParameters().Select(parameter => parameter.ParameterType.Name + " " + parameter.Name))})");

        var returned = method.Invoke(method.IsStatic ? null : instance, values);
        returned = await Unwrap(returned);
        return Print(args, returned);
    }

    private static bool List(string filter)
    {
        foreach (var type in Assemblies.SelectMany(assembly => assembly.GetExportedTypes())
                     .Where(type => type.FullName!.Contains(filter, StringComparison.OrdinalIgnoreCase)).OrderBy(type => type.FullName).Take(60))
        {
            Console.WriteLine(type.FullName);
            if (filter.Length == 0)
                continue;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                         .Where(method => !method.IsSpecialName))
                Console.WriteLine($"    {method.ReturnType.Name} {method.Name}({string.Join(", ", method.GetParameters().Select(parameter => parameter.ParameterType.Name + " " + parameter.Name))})");
        }

        return true;
    }

    private static Type FindType(string name)
    {
        var all = Assemblies.SelectMany(assembly => assembly.GetExportedTypes()).ToList();
        var matches = all.Where(type => string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(type.FullName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            throw new TypeLoadException($"找不到公开类型 {name}，用 --list 关键字 搜索。");
        var type = matches[0];
        if (!type.IsInterface && !type.IsAbstract)
            return type;

        var implementations = all.Where(candidate => candidate is { IsClass: true, IsAbstract: false } && type.IsAssignableFrom(candidate)).ToList();
        return implementations.Count == 1
            ? implementations[0]
            : throw new AmbiguousMatchException($"{name} 是接口/抽象类，实现有：{string.Join("、", implementations.Select(implementation => implementation.Name))}，请指定具体类。");
    }

    private static List<JsonElement> ReadArgs(DebugArgs args)
    {
        var text = args.Get("args-file") is { } file ? File.ReadAllText(file) : args.Get("args");
        return text is null ? [] : [.. JsonSerializer.Deserialize<JsonElement>(text).EnumerateArray()];
    }

    private static List<ParameterInfo> UserParameters(MethodInfo method, Services services) =>
        [.. method.GetParameters().Where(parameter => !services.CanInject(parameter.ParameterType))];

    private static object?[] Bind(MethodInfo method, List<JsonElement> jsonArgs, Services services, string? token)
    {
        var next = 0;
        return [.. method.GetParameters().Select(parameter =>
        {
            if (parameter.ParameterType == typeof(CancellationToken))
                return CancellationToken.None;
            if (parameter.ParameterType == typeof(ErpAccessToken))
                return string.IsNullOrEmpty(token) ? throw new ArgumentException("该方法需要令牌：加 --accesstoken xxx") : new ErpAccessToken(token);
            if (services.TryGet(parameter.ParameterType, out var service))
                return service;
            if (next >= jsonArgs.Count)
                return parameter.HasDefaultValue ? parameter.DefaultValue : (parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null);

            var element = jsonArgs[next++];
            return element.ValueKind == JsonValueKind.Null ? null : JsonSerializer.Deserialize(element, parameter.ParameterType, Json.Pretty);
        })];
    }

    private static async Task<object?> Unwrap(object? returned)
    {
        switch (returned)
        {
            case Task task:
                await task;
                return task.GetType().IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
            case { } value when value.GetType().FullName!.StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal):
                return await Unwrap(value.GetType().GetMethod("AsTask")!.Invoke(value, null));
            default:
                return returned;
        }
    }

    private static bool Print(DebugArgs args, object? result)
    {
        var passed = true;
        if (result is not null && result.GetType().GetProperty("IsErr") is { } isErr)
        {
            if ((bool)isErr.GetValue(result)!)
            {
                var error = result.GetType().GetProperty("Error")!.GetValue(result)!;
                args.Print($"OpResult 失败：{error.GetType().GetProperty("Message")?.GetValue(error) ?? error}");
                return false;
            }

            var valueProperty = result.GetType().GetProperty("Value");
            result = valueProperty?.GetValue(result);
            args.Print("OpResult 成功" + (valueProperty is null ? "" : "，Value："));
        }

        var text = result is null ? "(null / void)" : JsonSerializer.Serialize(result, result.GetType(), Json.Pretty);
        var max = int.TryParse(args.Get("max"), out var parsed) ? parsed : 6000;
        args.Print(max > 0 && text.Length > max ? text[..max] + $"\n…(已截断，共 {text.Length} 字符，--max 0 看全部)" : text);
        return passed;
    }

    /// <summary>内置服务容器：只解析公开构造函数里的已知服务，其余可空/有默认值的参数取默认。</summary>
    private sealed class Services
    {
        private readonly Dictionary<Type, object> _known = new();

        public Services(HttpClient http, string? token)
        {
            var agent = new PlatformAgentApiClient(http);
            _known[typeof(HttpClient)] = http;
            _known[typeof(TimeProvider)] = TimeProvider.System;
            _known[typeof(IPlatformAgentApiClient)] = agent;
            _known[typeof(PlatformAgentApiClient)] = agent;
            _known[typeof(IErpClient)] = new WxwErpClient(http);
            _known[typeof(IErpTokenStore)] = new MemoryTokenStore(token ?? "");
        }

        public bool CanInject(Type type) =>
            type == typeof(CancellationToken) || type == typeof(ErpAccessToken) || _known.ContainsKey(type);

        public bool TryGet(Type type, out object? service) => _known.TryGetValue(type, out service);

        public object Create(Type type)
        {
            var constructor = type.GetConstructors().OrderByDescending(candidate => candidate.GetParameters().Length).FirstOrDefault()
                              ?? throw new InvalidOperationException($"{type.Name} 没有公开构造函数。");
            var values = constructor.GetParameters().Select(parameter => Resolve(parameter)).ToArray();
            return constructor.Invoke(values);
        }

        private object? Resolve(ParameterInfo parameter)
        {
            var type = parameter.ParameterType;
            if (_known.TryGetValue(type, out var known))
                return known;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Microsoft.Extensions.Logging.ILogger<>))
                return typeof(NullLogger<>).MakeGenericType(type.GetGenericArguments()).GetField("Instance")!.GetValue(null);
            if (parameter.HasDefaultValue)
                return parameter.DefaultValue;
            throw new InvalidOperationException($"构造参数 {type.Name} {parameter.Name} 无法自动解析（内置服务：{string.Join("、", _known.Keys.Select(key => key.Name))}）。");
        }
    }

    private sealed class MemoryTokenStore(string value) : IErpTokenStore
    {
        public Task<OpResult.OpResult<ErpConfiguration>> GetConfigurationAsync(CancellationToken cancellationToken) =>
            Task.FromResult(OpResult.OpResults.Ok(new ErpConfiguration(value.Length > 0, new ErpAccessToken("x").BaseUrl)));

        public Task<OpResult.OpResult<ErpAccessToken>> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult<OpResult.OpResult<ErpAccessToken>>(value.Length == 0
                ? OpResult.OpResults.Err("尚未提供 --accesstoken。")
                : new ErpAccessToken(value));

        public Task<OpResult.OpResult> SaveAsync(string accessToken, string? baseUrl, CancellationToken cancellationToken) =>
            Task.FromResult(OpResult.OpResults.Ok());

        public Task<OpResult.OpResult> DeleteAsync(CancellationToken cancellationToken) =>
            Task.FromResult(OpResult.OpResults.Ok());
    }
}
