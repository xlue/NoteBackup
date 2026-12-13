using System.Diagnostics;
using System.Web;

namespace NoteBackup;

internal sealed record AppKeys(string Key, string Secret)
{
    public bool Complete => Key.Length > 0 && Secret.Length > 0;

    public void Save(string path) => Local.Save(path, ProtectedData.Protect(
        JsonSerializer.SerializeToUtf8Bytes(this), null, DataProtectionScope.CurrentUser));

    public static AppKeys Read(string path, Connection? active)
    {
        if (!File.Exists(path)) return new(active?.AppKey ?? "", active?.Secret ?? "");
        return JsonSerializer.Deserialize<AppKeys>(ProtectedData.Unprotect(File.ReadAllBytes(path), null,
            DataProtectionScope.CurrentUser)) ?? throw new CryptographicException();
    }
}

internal sealed record Connection(string Token, DateTimeOffset Until, string Parent, string Account,
    string AppKey, string Secret, string Refresh)
{
    public bool Expired => Until <= DateTimeOffset.UtcNow.AddMinutes(2);
    public string IndexPath => Path.Combine(Local.Home,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Account + "|" + Parent))) + ".json");

    public void Save(string path) => Local.Save(path, ProtectedData.Protect(
        JsonSerializer.SerializeToUtf8Bytes(this), null, DataProtectionScope.CurrentUser));

    public static Connection? Read(string path)
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<Connection>(ProtectedData.Unprotect(File.ReadAllBytes(path), null,
            DataProtectionScope.CurrentUser)) ?? throw new CryptographicException();
    }
}

internal static class Authorization
{
    public const string Redirect = "http://127.0.0.1:18763/baidu/callback/";
    public const string ConsoleUrl = "https://pan.baidu.com/union/console/applist";
    public static void Open(string address) => Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });

    internal static async Task<Connection> Connect(string key, string secret, Action<string> launch,
        HttpClient http, CancellationToken ct)
    {
        string state = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        string url = Web.Query("https://pan.baidu.com/union/oauth/authorize",
            ("client_id", key), ("redirect_uri", Redirect), ("show_dir", "1"), ("state", state));
        using var server = new HttpListener();
        server.Prefixes.Add(Redirect);
        try { server.Start(); }
        catch (HttpListenerException) { throw new BackupError("无法启动本机授权回调，请检查 18763 端口是否被占用。"); }
        launch(url);
        string code;
        while (true)
        {
            var ctx = await server.GetContextAsync().WaitAsync(ct);
            var q = ctx.Request.QueryString;
            bool valid = ctx.Request.HttpMethod == "GET" && ctx.Request.UserHostName == new Uri(Redirect).Authority &&
                ctx.Request.Url?.GetLeftPart(UriPartial.Path) == Redirect && q["state"] == state;
            code = q["code"] ?? "";
            bool ok = valid && q["error"] == null && q.GetValues("code")?.Length == 1 && code.Length > 0;
            using var response = ctx.Response;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.ContentType = "text/plain; charset=utf-8";
            response.StatusCode = ok ? 200 : 400;
            byte[] msg = Encoding.UTF8.GetBytes(ok ? "已收到授权，请返回笔记备份窗口查看连接结果。此页可以关闭。" : "本次授权未通过。");
            response.ContentLength64 = msg.Length;
            await response.OutputStream.WriteAsync(msg, ct);
            if (!valid) continue;
            if (!ok) throw new BackupError("授权未完成，可重新连接。");
            break;
        }
        server.Stop();
        var data = await Exchange(http, "code2token", new { client_id = key, client_secret = secret,
            code, redirect_uri = Redirect, state }, ct);
        if (data.Text("redirect_uri") is { Length: > 0 } callback &&
            (!Uri.TryCreate(callback, UriKind.Absolute, out var uri) || uri.GetLeftPart(UriPartial.Path) != Redirect ||
              HttpUtility.ParseQueryString(uri.Query)["state"] != state))
            throw new BackupError("百度返回的授权地址不匹配。");
        var auth = Parse(data, key, secret, "");
        return auth with { Account = await Account(http, auth.Token, ct) };
    }

    private static Task<JsonElement> Exchange(HttpClient http, string action, object body, CancellationToken ct) =>
        Web.Send(http, "https://pan.baidu.com/xpan/oauth/" + action,
            () => new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), cancellation: ct);

    private static Connection Parse(JsonElement data, string key, string secret, string account)
    {
        string token = data.Text("access_token");
        long ttl = data.Number("expires_in");
        if (token.Length == 0 || ttl < 120) throw new BackupError("请重新授权，百度没有返回有效凭据。");
        if (!data.TryGetProperty("authorized_paths", out var paths) || paths.ValueKind != JsonValueKind.Array ||
            paths.GetArrayLength() != 1)
            throw new BackupError("请使用指定目录授权，只保留百度默认选中的应用专属文件夹。");
        string parent = paths[0].ToString().TrimEnd('/');
        if (!parent.StartsWith("/apps/", StringComparison.Ordinal) || !Names.Valid(parent[1..]) || parent[6..].Contains('/'))
            throw new BackupError("请重新授权，只选择「我的应用数据」中的应用专属文件夹。");
        return new(token, DateTimeOffset.UtcNow.AddSeconds(ttl), parent, account, key, secret, data.Text("refresh_token"));
    }

    public static async Task<Connection> Renew(Connection current, HttpClient http, string keyFile)
    {
        if (current.Until > DateTimeOffset.UtcNow.AddDays(2)) return current;
        if (current.Refresh == "")
        {
            if (current.Expired) throw new BackupError("授权已到期，请重新连接百度网盘。");
            return current;
        }
        // refresh_token 单次有效，不能盲重试。换取成功后先原子落盘，再发起其他请求。
        var data = await Exchange(http, "refreshtoken", new { client_id = current.AppKey,
            client_secret = current.Secret, refresh_token = current.Refresh }, default);
        var fresh = Parse(data, current.AppKey, current.Secret, current.Account);
        if (fresh.Parent != current.Parent || fresh.Refresh == "" || fresh.Refresh == current.Refresh)
            throw new BackupError("续期结果与原授权不符，请重新连接。");
        fresh.Save(keyFile);
        return fresh;
    }

    public static async Task<string> Account(HttpClient http, string token, CancellationToken ct)
    {
        var user = await Web.Send(http, Web.Query("https://pan.baidu.com/rest/2.0/xpan/nas",
            ("method", "uinfo"), ("access_token", token)), retry: true, cancellation: ct);
        if (user.Number("uk") <= 0) throw new BackupError("无法确认百度网盘账号。");
        return user.Text("uk");
    }
}
