using System.Globalization;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace NoteBackup;

internal static class Web
{
    public static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(65),
        MaxResponseContentBufferSize = 12 * 1024 * 1024,
        DefaultRequestHeaders = { UserAgent = { new ProductInfoHeaderValue("NoteBackup", "1.0") } }
    };

    public static string Query(string endpoint, params (string Key, string Value)[] args) =>
        endpoint + "?" + string.Join("&", args.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));

    public static long Number(this JsonElement obj, string field)
    {
        if (!obj.TryGetProperty(field, out var value) || !long.TryParse(value.ToString(), CultureInfo.InvariantCulture, out long n))
            throw new BackupError($"网盘返回的信息缺少 {field}，无法核对结果。");
        return n;
    }

    public static string Text(this JsonElement obj, string field) =>
        obj.TryGetProperty(field, out var value) ? value.ToString() : "";

    public static void Check(long code)
    {
        if (code == 0) return;
        var detail = code switch
        {
            -6 or 110 or 20016 or 20017 or 20037 or 20040 or 31045 => "请重新授权并检查应用的目录权限",
            111 => "网盘仍在处理其他任务，请稍后重试",
            20030 => "请检查回调地址和末尾的斜杠，修改后可能需要等一小时",
            20038 => "请检查应用的 AppKey 和 SecretKey",
            20013 or 20031 or 31024 => "请检查应用是否已开通相应的网盘权限",
            -7 => "文件名不符合网盘要求",
            12 => "文件操作未完成，请查看同步记录中的操作和文件名",
            -8 => "已存在同名文件",
            -9 => "找不到目录，请核对授权路径",
            -10 or 31190 => "网盘空间不足",
            20012 or 31034 or 31023 => "访问频率受限，请稍后再试",
            _ => "请核对应用权限和文件路径"
        };
        throw new BackupError($"百度网盘返回 {code}，{detail}。");
    }

    public static async Task<JsonElement> Send(HttpClient http, string url, Func<HttpContent>? post = null,
        bool retry = false, bool pcs = false, CancellationToken cancellation = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(post == null ? HttpMethod.Get : HttpMethod.Post, url) { Content = post?.Invoke() };
                using var response = await http.SendAsync(request, cancellation);
                if ((int)response.StatusCode >= 500 || (int)response.StatusCode is 408 or 429) throw new HttpRequestException();
                using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation));
                var root = body.RootElement;
                if (root.TryGetProperty("error_code", out _)) Check(root.Number("error_code"));
                if (root.TryGetProperty("errno", out _) || !pcs)
                {
                    var code = root.Number("errno");
                    if (code == 12 && root.TryGetProperty("info", out var items) && items.ValueKind == JsonValueKind.Array)
                        foreach (var item in items.EnumerateArray())
                            if (item.TryGetProperty("errno", out _)) Check(item.Number("errno"));
                    Check(code);
                }
                if (!response.IsSuccessStatusCode) throw new BackupError($"百度网盘请求未通过（HTTP {(int)response.StatusCode}）。");
                if (root.Text("error") != "") throw new BackupError("网盘拒绝请求，请检查应用权限。");
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    if (data.TryGetProperty("errno", out _)) Check(data.Number("errno"));
                    return data.Clone();
                }
                return root.Clone();
            }
            catch (Exception e) when (retry && attempt < 2 && !cancellation.IsCancellationRequested &&
                                       e is HttpRequestException or TaskCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancellation);
            }
        }
    }
}

internal sealed class Baidu(HttpClient http, string token, string parent) : ICloud
{
    private const string FileApi = "https://pan.baidu.com/rest/2.0/xpan/file";
    private const string LocateApi = "https://d.pcs.baidu.com/rest/2.0/pcs/file";

    // 百度拒绝部分四字节字符。保留原始索引路径，只在网盘边界转义，字面前缀加一个 +。
    internal static string EncodePath(string path) =>
        Regex.Replace(path.Replace("[U+", "[U++"), @"[\uD800-\uDBFF][\uDC00-\uDFFF]",
            m => $"[U+{char.ConvertToUtf32(m.Value, 0):X}]");

    internal static string DecodeName(string name) =>
        Regex.Replace(name, @"\[U\+(\+|(?:[1-9A-F][0-9A-F]{4}|10[0-9A-F]{4})\])",
            m => m.Groups[1].Value == "+" ? "[U+" :
                char.ConvertFromUtf32(Convert.ToInt32(m.Groups[1].Value[..^1], 16)));

    private string Full(string path)
    {
        if (path == "") return parent;
        if (!Names.Valid(path) || !(path == Names.Root || path.StartsWith(Names.Root + "/", StringComparison.Ordinal)))
            throw new BackupError("路径超出备份范围，已停止。");
        return parent.TrimEnd('/') + "/" + EncodePath(path);
    }

    private Task<JsonElement> Post(string method, Dictionary<string, string> fields, string? action = null)
    {
        string url = Web.Query(FileApi, ("method", method), ("access_token", token));
        if (action != null) url += "&opera=" + action;
        return Web.Send(http, url, () => new FormUrlEncodedContent(fields), retry: method == "precreate");
    }

    public async Task<List<Remote>> List(string dir)
    {
        const int limit = 1000;
        string folder = Full(dir);
        var result = new List<Remote>();
        var seen = new HashSet<string>();
        while (true)
        {
            string url = Web.Query(FileApi, ("method", "list"), ("dir", folder), ("access_token", token),
                ("start", result.Count.ToString()), ("limit", limit.ToString()), ("order", "name"), ("showempty", "1"));
            var response = await Web.Send(http, url, retry: true);
            if (!response.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new BackupError("网盘没有返回完整目录，本次已暂停。");
            foreach (var item in list.EnumerateArray())
            {
                string raw = item.Text("server_filename");
                string name = DecodeName(raw);
                string id = item.Text("fs_id");
                bool isDir = item.Number("isdir") == 1;
                if (name == "" || name.Contains('/') || !Names.Valid(name) || !seen.Add(name) ||
                    id is "" or "0" || EncodePath(name) != raw || item.Text("path") != folder.TrimEnd('/') + "/" + raw)
                    throw new BackupError("网盘目录与请求不符，请检查授权目录。");
                result.Add(new(name, isDir, id, isDir ? 0 : item.Number("size"), item.Text("md5")));
            }
            if (list.GetArrayLength() < limit) return result;
        }
    }

    public async Task MakeDirectory(string path)
    {
        var result = await Post("create", new() { ["path"] = Full(path), ["isdir"] = "1", ["rtype"] = "0" });
        if (result.Text("path") != Full(path)) throw new BackupError("创建的目录与预期不符。");
    }

    private async Task<(string Api, DateTimeOffset Until)> Locate(string path, string id)
    {
        string url = Web.Query(LocateApi, ("method", "locateupload"), ("appid", "250528"), ("access_token", token),
            ("path", path), ("uploadid", id), ("upload_version", "2.0"));
        var response = await Web.Send(http, url, retry: true, pcs: true);
        if (response.TryGetProperty("servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
            foreach (var server in servers.EnumerateArray())
            {
                if (!Uri.TryCreate(server.Text("server"), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                    !uri.IsDefaultPort || uri.UserInfo != "" || !uri.Host.EndsWith(".pcs.baidu.com", StringComparison.OrdinalIgnoreCase))
                    continue;
                var expires = Math.Clamp(response.Number("expire"), 1, 60);
                return ($"https://{uri.Host}/rest/2.0/pcs/superfile2", DateTimeOffset.UtcNow.AddSeconds(expires));
            }
        throw new BackupError("没有可用的百度上传地址，请稍后再试。");
    }

    public async Task<string?> Upload(string path, SourceFile file)
    {
        string remote = Full(path);
        if (file.Blocks.Length > 1024) throw new BackupError("单个文件超过此版本支持的 4 GB 上传上限。");
        using var input = File.Open(file.PathOnDisk, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length != file.Hash.Size || Convert.ToHexStringLower(SHA256.HashData(input)) != file.Hash.Sha256)
            throw new BackupError($"扫描后文件已改变，将在下次备份时重新读取。{Names.Leaf(path)}");
        var fields = new Dictionary<string, string>
        {
            ["path"] = remote, ["size"] = input.Length.ToString(CultureInfo.InvariantCulture),
            ["block_list"] = JsonSerializer.Serialize(file.Blocks), ["isdir"] = "0",
            ["autoinit"] = "1", ["rtype"] = "0",
            ["local_mtime"] = new DateTimeOffset(File.GetLastWriteTimeUtc(file.PathOnDisk)).ToUnixTimeSeconds().ToString()
        };
        var pre = await Post("precreate", fields);
        if (pre.Text("return_type") == "2" && pre.Text("uploadid") == "") return null;
        string uploadId = pre.Text("uploadid");
        if (uploadId == "" || !pre.TryGetProperty("block_list", out var parts) || parts.ValueKind != JsonValueKind.Array)
            throw new BackupError("网盘没有返回可用的上传任务。");
        byte[] buffer = new byte[(int)Math.Min(input.Length, SourceFile.BlockSize)];
        (string Api, DateTimeOffset Until) endpoint = ("", DateTimeOffset.MinValue);
        foreach (var part in parts.EnumerateArray())
        {
            if (!int.TryParse(part.ToString(), out int i) || i < 0 || i >= file.Blocks.Length)
                throw new BackupError("网盘返回的文件分片序号异常。");
            input.Position = (long)i * SourceFile.BlockSize;
            int count = (int)Math.Min(input.Length - input.Position, SourceFile.BlockSize);
            input.ReadExactly(buffer.AsSpan(0, count));
            if (DateTimeOffset.UtcNow >= endpoint.Until) endpoint = await Locate(remote, uploadId);
            string url = Web.Query(endpoint.Api, ("method", "upload"), ("type", "tmpfile"), ("access_token", token),
                ("path", remote), ("uploadid", uploadId), ("partseq", i.ToString()));
            var result = await Web.Send(http, url, () =>
            {
                var bytes = new ByteArrayContent(buffer, 0, count);
                bytes.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return new MultipartFormDataContent { { bytes, "file", "file" } };
            }, retry: true, pcs: true);
            if (!string.Equals(result.Text("md5"), file.Blocks[i], StringComparison.OrdinalIgnoreCase))
                throw new BackupError($"第 {i+1} 个分片校验失败，未替换旧文件。");
        }
        fields.Remove("autoinit");
        fields["uploadid"] = uploadId;
        var created = await Post("create", fields);
        if (created.Text("path") != remote || created.Number("size") != file.Hash.Size || created.Text("fs_id") is "" or "0")
            throw new BackupError("网盘上传路径或大小不符，已暂停。");
        return created.Text("fs_id");
    }

    private async Task Manage(string action, string list)
    {
        var fields = new Dictionary<string, string> { ["async"] = "0", ["filelist"] = list };
        if (action != "delete") fields["ondup"] = "fail";
        var result = await Post("filemanager", fields, action);
        if (result.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Array)
            foreach (var item in info.EnumerateArray()) Web.Check(item.Number("errno"));
        if (result.Text("taskid") is not ("" or "0")) throw new BackupError("网盘仍在处理文件，下次同步将重新核对。");
    }

    public Task Move(string from, string to)
    {
        if (!from.StartsWith(Names.Current + "/", StringComparison.Ordinal) ||
            !new[] { Names.Current, Names.Deleted, Names.History }.Any(folder => to.StartsWith(folder + "/", StringComparison.Ordinal)))
            throw new BackupError("移动范围异常。");
        if (!Names.Valid(to)) throw new BackupError("目标路径不正确。");
        if (Names.Parent(from) == Names.Parent(to))
            return Manage("rename", JsonSerializer.Serialize(new[] { new { path = Full(from), newname = EncodePath(Names.Leaf(to)) } }));
        return Manage("move", JsonSerializer.Serialize(new[] { new { path = Full(from),
            dest = Full(Names.Parent(to)), newname = EncodePath(Names.Leaf(to)) } }));
    }

    public Task DeleteHistory(string path)
    {
        if (!path.StartsWith(Names.History + "/", StringComparison.Ordinal)) throw new BackupError("只能清理历史版本。");
        return Manage("delete", JsonSerializer.Serialize(new[] { Full(path) }));
    }
}
