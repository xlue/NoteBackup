global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Net;
global using System.Net.Http;
global using System.Security.Cryptography;
global using System.Text;
global using System.Text.Json;
global using System.Threading;
global using System.Threading.Tasks;

namespace NoteBackup;

internal sealed class BackupError(string message) : Exception(message);

internal static class Local
{
    public static string Source { get; private set; } = "";
    public static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NoteBackup");
    public static readonly string LogFile = Path.Combine(Home, "同步记录.txt");
    public static readonly string KeyFile = Path.Combine(Home, "auth.dat");

    internal static bool LoadSource(string home, Func<string?>? choose)
    {
        string settings = Path.Combine(home, "source.dat");
        bool saved = File.Exists(settings);
        if (!saved && File.Exists(Path.Combine(home, "auth.dat")))
            throw new BackupError("找不到原备份目录设置，请恢复 source.dat，避免将其他文件夹同步到原位置。");
        string? folder = saved ? Encoding.UTF8.GetString(ProtectedData.Unprotect(
            File.ReadAllBytes(settings), null, DataProtectionScope.CurrentUser)) : choose?.Invoke();
        if (folder == null) return false;
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new BackupError("无法访问备份目录，请检查磁盘连接和文件夹路径。");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetDirectoryName(folder) == null ||
            (folder + Path.DirectorySeparatorChar).StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            (home + Path.DirectorySeparatorChar).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new BackupError("请选择单独的笔记文件夹，不能选择整个磁盘或包含本程序设置的目录。");
        if (!saved) Save(settings, ProtectedData.Protect(Encoding.UTF8.GetBytes(folder), null, DataProtectionScope.CurrentUser));
        Source = folder;
        return true;
    }

    public static void Save(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }

    public static void Log(string text)
    {
        Directory.CreateDirectory(Home);
        File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}", Encoding.UTF8);
    }

    public static string Message(Exception ex) => ex switch
    {
        BackupError => ex.Message,
        OperationCanceledException => "请求超时或已取消，请稍后重试。",
        HttpRequestException => "无法连接百度网盘，请检查网络。",
        UnauthorizedAccessException => "没有访问权限，请检查文件夹和 Windows 权限。",
        CryptographicException => "无法读取本机授权，请重新连接百度网盘。",
        IOException => "本地文件读写失败，可能被占用或磁盘不可用。",
        JsonException => "备份记录或网盘返回的数据不完整，本次已停止。",
        _ => $"操作未完成（{ex.GetType().Name}），请重试。"
    };
}

internal record Fingerprint(long Size, string Sha256, string Md5, string? CloudTag = null);
internal record SourceFile(string PathOnDisk, Fingerprint Hash, string[] Blocks)
{
    public const int BlockSize = 4 * 1024 * 1024;

    public static SourceFile Read(string path, byte[] buffer)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var parts = new List<string>();
        do
        {
            int length = stream.ReadAtLeast(buffer, buffer.Length, false);
            sha.AppendData(buffer, 0, length);
            md5.AppendData(buffer, 0, length);
            parts.Add(Convert.ToHexStringLower(MD5.HashData(buffer.AsSpan(0, length))));
        } while (stream.Position < stream.Length);
        return new(path, new(stream.Length, Convert.ToHexStringLower(sha.GetHashAndReset()),
            Convert.ToHexStringLower(md5.GetHashAndReset())), parts.ToArray());
    }
}

internal sealed class Snapshot
{
    public Dictionary<string, SourceFile> Files { get; } = new();
    public HashSet<string> Directories { get; } = new();
    public long Size => Files.Values.Sum(file => file.Hash.Size);
    public string Root { get; }
    private Snapshot(string root) => Root = root;

    public static Snapshot Scan(string root)
    {
        if (!Directory.Exists(root)) throw new BackupError($"找不到 {root}，已暂停备份。");
        var snapshot = new Snapshot(root);
        var buffer = new byte[SourceFile.BlockSize];
        void Visit(DirectoryInfo folder)
        {
            if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new BackupError("目录中有链接，无法确认文件范围，已暂停备份。");
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                string key = Path.GetRelativePath(root, item.FullName).Replace('\\', '/');
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new BackupError($"发现链接，已暂停备份。请检查 {key}");
                if (item is DirectoryInfo dir)
                {
                    snapshot.Directories.Add(key);
                    Visit(dir);
                }
                else
                {
                    try { snapshot.Files.Add(key, SourceFile.Read(item.FullName, buffer)); }
                    catch (IOException) { throw new BackupError($"无法完整读取 {key}，已暂停备份。"); }
                }
            }
        }
        Visit(new DirectoryInfo(root));
        return snapshot;
    }

    public void CheckMissing(string key, bool wasFolder)
    {
        if (!Directory.Exists(Root)) throw new BackupError("本地目录已断开，已暂停归档。");
        try
        {
            var attrs = File.GetAttributes(Path.Combine(Root, key));
            if (attrs.HasFlag(FileAttributes.Directory) != wasFolder &&
                (wasFolder ? Files.ContainsKey(key) : Directories.Contains(key))) return;
        }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) when (Directory.Exists(Root)) { return; }
        throw new BackupError($"扫描后 {key} 又发生了变化，下次同步再处理。");
    }
}

internal record Remote(string Name, bool Folder, string Id, long Size, string CloudTag)
{
    public bool Matches(Fingerprint hash) => !Folder && Size == hash.Size &&
        !string.IsNullOrEmpty(CloudTag) && CloudTag == hash.CloudTag;
}

internal interface ICloud
{
    Task<List<Remote>> List(string dir);
    Task MakeDirectory(string path);
    Task<string?> Upload(string path, SourceFile file);
    Task Move(string from, string to);
    Task DeleteHistory(string path);
}

internal static class Names
{
    public const string Root = "Notes";
    public const string Current = Root + "/当前文件";
    public const string Deleted = Root + "/已删除";
    public const string History = Root + "/历史版本";
    public static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
    public static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];
    public static bool Valid(string path) => !path.Contains('\\') && !path.Any(char.IsControl) &&
        path.Split('/').All(part => part is not ("" or "." or ".."));
}

// 每轮只缓存已读的目录。写入后作废相关列表，校验时由网盘重新返回结果。
internal sealed class CloudTree(ICloud cloud)
{
    private readonly Dictionary<string, Dictionary<string, Remote>> cache = new();

    public async Task<Dictionary<string, Remote>> Children(string path)
    {
        if (!cache.TryGetValue(path, out var entries))
        {
            var list = await cloud.List(path);
            entries = list.ToDictionary(x => x.Name, StringComparer.Ordinal);
            cache[path] = entries;
        }
        return entries;
    }

    public async Task<Remote?> Find(string path)
    {
        var entries = await Children(Names.Parent(path));
        return entries.GetValueOrDefault(Names.Leaf(path));
    }

    public async Task Ensure(string path)
    {
        if (path == "") return;
        await Ensure(Names.Parent(path));
        var existing = await Find(path);
        if (existing?.Folder == true) return;
        if (existing != null) throw new BackupError($"网盘同名文件占用了目录 {path}");
        await cloud.MakeDirectory(path);
        cache.Remove(Names.Parent(path));
        if ((await Find(path))?.Folder != true) throw new BackupError($"无法确认网盘目录 {path}");
    }

    public async Task<Remote> Verify(string path, Fingerprint hash)
    {
        var file = await Find(path);
        return file?.Matches(hash) == true ? file : throw new BackupError($"网盘文件校验未通过，已保留备份记录。请检查 {path}");
    }

    public async Task<Fingerprint> Stage(string path, SourceFile file)
    {
        string? receipt = await cloud.Upload(path, file);
        cache.Remove(Names.Parent(path));
        return await ConfirmStage(path, file.Hash, receipt);
    }

    public async Task<Fingerprint> ConfirmStage(string path, Fingerprint hash, string? receipt)
    {
        var stored = await Find(path);
        if (stored == null || stored.Folder || stored.Size != hash.Size || string.IsNullOrEmpty(stored.CloudTag) ||
            (receipt != null && receipt != stored.Id))
            throw new BackupError($"上传回执与网盘文件不匹配，已暂停。请检查 {path}");
        // list.md5 是百度的云端标识，不能直接与本地文件 MD5 比较。
        return hash with { CloudTag = stored.CloudTag };
    }

    public async Task Move(string from, string to)
    {
        await Ensure(Names.Parent(to));
        if (await Find(to) != null) throw new BackupError($"已有同名备份，已停止以免覆盖。请检查 {to}");
        try { await cloud.Move(from, to); }
        catch (BackupError e)
        {
            string action = Names.Parent(from) == Names.Parent(to) ? "重命名" : "移动";
            throw new BackupError($"网盘{action}失败，目标为 {to}。{e.Message}");
        }
        cache.Remove(Names.Parent(from));
        cache.Remove(Names.Parent(to));
        if (await Find(from) != null || await Find(to) == null) throw new BackupError($"网盘尚未确认移动结果，请稍后重试。{from}");
    }

    public async Task RemoveVersion(string path, string id, Fingerprint hash)
    {
        if (!path.StartsWith(Names.History + "/", StringComparison.Ordinal) || !Names.Valid(path))
            throw new BackupError("历史文件路径异常，已暂停清理。");
        cache.Remove(Names.Parent(path));
        var existing = await Find(path);
        if (existing == null) return;
        if (existing.Id != id || !existing.Matches(hash)) throw new BackupError($"历史文件已被替换，未清理 {path}");
        await cloud.DeleteHistory(path);
        cache.Remove(Names.Parent(path));
        if (await Find(path) != null) throw new BackupError("旧版本清理尚未完成，下次同步将重试。");
    }
}
