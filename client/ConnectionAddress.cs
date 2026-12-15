using System.Text.Json;

namespace VoiceBridge.Client;

internal sealed record ShareCode(Uri Ws, string Token, string Name)
{
    public static ShareCode Parse(string code)
    {
        const string prefix = "vb1://";
        code = code.Trim();
        if (!code.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || code.Length > 16_384)
            throw new FormatException("请输入有效的 vb1:// 连接码。");
        try
        {
            var encoded = code[prefix.Length..].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            using var json = JsonDocument.Parse(Convert.FromBase64String(encoded));
            var token = json.RootElement.String("token")?.Trim();
            if (string.IsNullOrEmpty(token)) throw new FormatException();
            return new ShareCode(ConnectionAddress.Parse(json.RootElement.String("ws") ?? ""), token,
                json.RootElement.String("name")?.Trim() ?? "");
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new FormatException("连接码格式无效，或缺少服务器地址和 Token。");
        }
    }
}

internal static class ConnectionAddress
{
    public static Uri Parse(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("ws" or "wss") || uri.Host.Length == 0
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new FormatException("服务器地址必须是 ws:// 或 wss://。");
        return uri.AbsolutePath == "/" ? new UriBuilder(uri) { Path = "/ws/bridge" }.Uri : uri;
    }

    public static Uri ForSocket(ClientConfig config)
    {
        var uri = Parse(config.ServerWsUrl);
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !new[] { "token", "client_id", "client_name" }.Contains(
                Uri.UnescapeDataString(part.Split('=', 2)[0]), StringComparer.OrdinalIgnoreCase));
        return new UriBuilder(uri)
        {
            Query = string.Join("&", query.Concat(new[]
            {
                "token=" + Uri.EscapeDataString(ReadToken(config)),
                "client_id=" + Uri.EscapeDataString(config.ClientId),
                "client_name=" + Uri.EscapeDataString(config.ClientName)
            }))
        }.Uri;
    }

    public static string ReadToken(ClientConfig config)
    {
        if (config.Token.Length != 0 || config.ServerWsUrl.Length == 0) return config.Token;
        foreach (var part in Parse(config.ServerWsUrl).Query.TrimStart('?').Split('&'))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && Uri.UnescapeDataString(pair[0]).Equals("token", StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(pair[1].Replace('+', ' '));
        }
        return "";
    }

    public static Uri ForRest(string ws, string path)
    {
        var uri = Parse(ws);
        var wsPath = uri.AbsolutePath;
        var prefixLength = wsPath.EndsWith("/ws/bridge", StringComparison.OrdinalIgnoreCase)
            ? wsPath.Length - "/ws/bridge".Length : 0;
        return new UriBuilder(uri)
        {
            Scheme = uri.Scheme == "wss" ? "https" : "http",
            Path = wsPath[..prefixLength] + path,
            Query = ""
        }.Uri;
    }
}
