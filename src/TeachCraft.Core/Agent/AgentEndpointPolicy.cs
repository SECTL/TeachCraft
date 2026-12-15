using System;
using System.Net;

namespace TeachCraft.Core.Agent;

/// <summary>
/// 校验用户配置的外部模型接口地址，阻止明文传输与非法的地址形式，防止 API 密钥与上下文泄露。
/// </summary>
public static class AgentEndpointPolicy
{
    public const string EmptyUrlMessage = "请先填写接口地址（Base URL）。";
    public const string InvalidUrlMessage = "接口地址格式不正确，请输入完整的 https:// 地址。";
    public const string UserInfoRejectedMessage = "接口地址不能包含用户名或密码字段，请把密钥填在专用输入框中。";
    public const string FragmentRejectedMessage = "接口地址不能包含 # 片段标识。";
    public const string PlainHttpRejectedMessage = "非本机服务禁止使用明文 http://，请改用 https:// 以保护 API 密钥与会话内容。";
    public const string UnsupportedSchemeMessage = "接口地址仅支持 https://（或本机 localhost / 127.0.0.1 的 http://）。";

    public static bool TryValidateBaseUrl(string? baseUrl, out Uri? uri, out string? error)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            error = EmptyUrlMessage;
            return false;
        }

        var trimmed = baseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            error = InvalidUrlMessage;
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = UserInfoRejectedMessage;
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.Fragment))
        {
            error = FragmentRejectedMessage;
            return false;
        }

        var scheme = parsed.Scheme.ToLowerInvariant();
        if (scheme == Uri.UriSchemeHttps)
        {
            if (string.IsNullOrWhiteSpace(parsed.Host))
            {
                error = InvalidUrlMessage;
                return false;
            }

            uri = parsed;
            error = null;
            return true;
        }

        if (scheme == Uri.UriSchemeHttp)
        {
            if (IsLoopbackEndpoint(parsed))
            {
                uri = parsed;
                error = null;
                return true;
            }

            error = PlainHttpRejectedMessage;
            return false;
        }

        error = UnsupportedSchemeMessage;
        return false;
    }

    private static bool IsLoopbackEndpoint(Uri uri)
    {
        if (uri.IsLoopback)
            return true;

        var host = uri.IdnHost.Trim('[', ']');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }
}
