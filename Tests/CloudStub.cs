using NoteBackup;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;

namespace NoteBackup.Tests;

// 保留目录、标识和摘要，不落盘保存被测笔记。测试期间不请求任何外部地址。
internal sealed class CloudStub : ICloud
{
    public readonly Dictionary<string, Remote> Items = new();
    public int Uploads, Moves, Removed;
    public bool FailUpload, FailMoveAfterWrite, FailBeforeDelete;
    private int nextId;
    public Task<List<Remote>> List(string dir)
    {
        if (dir != "" && !Items[dir].Folder) throw new Exception("目录不存在");
        return Task.FromResult(Items.Where(kv => Names.Parent(kv.Key) == dir).Select(kv => kv.Value).ToList());
    }

    public Task MakeDirectory(string path)
    {
        Items.Add(path, new(Names.Leaf(path), true, (++nextId).ToString(), 0, ""));
        return Task.CompletedTask;
    }

    public Task<string?> Upload(string path, SourceFile file)
    {
        if (FailUpload) throw new IOException("模拟上传中断");
        Uploads++;
        Items.Add(path, new(Names.Leaf(path), false, (++nextId).ToString(), file.Hash.Size, "pan-" + file.Hash.Md5));
        return Task.FromResult<string?>(Items[path].Id);
    }

    public Task Move(string from, string to)
    {
        if (!Items.ContainsKey(from)) throw new Exception("缺少源文件");
        foreach (var k in Items.Keys.Where(k => k == from || k.StartsWith(from + "/", StringComparison.Ordinal)).ToArray())
        {
            string dest = to + k[from.Length..];
            Items.Add(dest, Items[k] with { Name = Names.Leaf(dest) });
            Items.Remove(k);
        }
        Moves++;
        if (FailMoveAfterWrite) throw new IOException("模拟移动成功后中断");
        return Task.CompletedTask;
    }

    public Task DeleteHistory(string path)
    {
        if (FailBeforeDelete) throw new IOException("模拟清理前中断");
        if (!path.StartsWith(Names.History + "/") || !Items.Remove(path)) throw new Exception("错误清理目标");
        Removed++;
        return Task.CompletedTask;
    }
}

internal sealed class FakeHttp : HttpMessageHandler
{
    public List<int> Parts = new();
    public bool BadBlock, Instant, ItemError, Transient, BadHost;
    public int ListingCalls;
    public string? LastFileList;
    public bool InvalidName;
    public string? ExpectedState;
    public string? UploadedPath;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        var uri = req.RequestUri!;
        var q = HttpUtility.ParseQueryString(uri.Query);
        if (uri.Scheme != "https" || uri.Host is not ("pan.baidu.com" or "d.pcs.baidu.com" or "c3.pcs.baidu.com"))
            throw new Exception("非预期的地址");
        if (uri.AbsolutePath.StartsWith("/xpan/oauth/", StringComparison.Ordinal))
        {
            var values = JsonSerializer.Deserialize<Dictionary<string,string>>(await req.Content!.ReadAsStringAsync(ct))!;
            if (req.Method != HttpMethod.Post || uri.Query != "" || values["client_id"] != "app" ||
                values["client_secret"] != "sample_secret") throw new Exception("密钥传递错误");
            if (uri.AbsolutePath == "/xpan/oauth/refreshtoken" && values["refresh_token"] == "single-use")
                return Json(new { errno = 0, access_token = "renewed", expires_in = 2592000,
                    refresh_token = "rotated", authorized_paths = new[] { "/apps/备份" } });
            if (values["code"] != "sample" || values["state"] != ExpectedState || values["redirect_uri"] != Authorization.Redirect)
                throw new Exception("回调参数错误");
            return Json(new { errno = 0, data = new { access_token = "local_test", expires_in = 3600, refresh_token = "single-use",
                redirect_uri = Authorization.Redirect + "?state=" + ExpectedState, authorized_paths = new[] { "/apps/备份" } } });
        }
        if (q["access_token"] != "local_test") throw new Exception("授权信息缺失");
        if (q["method"] == "uinfo") return Json(new { errno = 0, uk = 593, baidu_name = "测试" });
        if (q["method"] == "list")
        {
            ListingCalls++;
            if (Transient) { Transient = false; return new(HttpStatusCode.ServiceUnavailable); }
            int start = int.Parse(q["start"]!);
            return Json(new { errno = 0, list = Enumerable.Range(start, start == 0 ? 1000 : 2)
                .Select(i => new { server_filename = $"a{i}", path = q["dir"] + $"/a{i}", fs_id = i+1, isdir = 0, size = 4, md5 = "hash" }) });
        }
        if (q["method"] == "locateupload" && q["appid"] == "250528" && q["uploadid"] == "a+/=1" && q["upload_version"] == "2.0")
            return Json(new { error_code = 0, expire = 60, servers = new[] { new { server = BadHost ? "https://invalid.example" : "https://c3.pcs.baidu.com" } } });
        if (q["method"] == "upload" && uri.Host == "c3.pcs.baidu.com" && q["type"] == "tmpfile" && q["uploadid"] == "a+/=1")
        {
            int i = int.Parse(q["partseq"]!);
            Parts.Add(i);
            byte[] data = await ((MultipartFormDataContent)req.Content!).Single().ReadAsByteArrayAsync(ct);
            return Json(new { md5 = BadBlock ? "bad" : Convert.ToHexStringLower(MD5.HashData(data)) });
        }
        var form = HttpUtility.ParseQueryString(await req.Content!.ReadAsStringAsync(ct));
        if (q["method"] == "filemanager")
        {
            LastFileList = form["filelist"];
            if (InvalidName) return Json(new { errno = 12, info = new[] { new { errno = -7 } } });
            if (form["async"] != "0" || form["ondup"] != "fail") throw new Exception("冲突策略异常");
            return Json(new { errno = 0, info = new[] { new { errno = ItemError ? -8 : 0 } } });
        }
        if (q["method"] == "precreate" && form["autoinit"] == "1")
        {
            if (Instant) return Json(new { errno = 0, return_type = 2 });
            return Json(new { errno = 0, uploadid = "a+/=1", block_list = new[] { 1, 0 } });
        }
        if (q["method"] == "create" && form["uploadid"] == "a+/=1")
        {
            UploadedPath = form["path"];
            if (JsonSerializer.Deserialize<string[]>(form["block_list"]!)!.Length != 2) throw new Exception("分片不完整");
            return Json(new { errno = 0, path = UploadedPath, size = form["size"], fs_id = 781 });
        }
        throw new Exception("意外请求");
    }
}
