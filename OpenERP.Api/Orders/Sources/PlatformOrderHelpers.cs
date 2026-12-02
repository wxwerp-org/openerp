using System.Globalization;

namespace OpenERP.Api.Orders.Sources;

/// <summary>订单来源共用的失败提示：平台报告授权类错误时给出统一的重新授权提示，其余带上平台原文。</summary>
internal static class PlatformFailure
{
    public const string AuthorizationExpired = "该店铺的平台授权已失效，请在旺销王重新授权后重试。";

    private static readonly string[] AuthorizationHints =
        ["access_token", "accesstoken", "unauthorized", "unauthorised", "授权", "未授权", "认证失败", "invalid_grant"];

    public static string Message(string platform, string what, string? detail) =>
        detail is not null && AuthorizationHints.Any(hint => detail.Contains(hint, StringComparison.OrdinalIgnoreCase))
            ? AuthorizationExpired
            : $"{platform} {what}查询失败：{detail ?? "未知错误"}";
}

/// <summary>把各平台的时间文本整理成订单存储能解析的形式（10 位秒级时间戳或 <c>yyyy-MM-dd[ T]HH:mm:ss</c>）。</summary>
internal static class PlatformTime
{
    public static OrderTimeValue? Value(string? raw, string source) =>
        Normalize(raw) is { } text ? new OrderTimeValue(text, source) : null;

    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();
        // 13 位毫秒时间戳换算成秒。
        if (text.Length == 13 && text.All(char.IsAsciiDigit) && long.TryParse(text, CultureInfo.InvariantCulture, out var millis))
            return (millis / 1000).ToString(CultureInfo.InvariantCulture);
        // yyyy/MM/dd 改成 yyyy-MM-dd，其余保持原样。
        if (text.Length >= 10 && text[4] == '/' && text[7] == '/')
            text = $"{text[..4]}-{text[5..7]}-{text[8..]}";
        return text;
    }
}
