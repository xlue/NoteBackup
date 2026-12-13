using static NoteBackup.Names;

namespace NoteBackup;

internal record VersionCopy(string Path, string Id, Fingerprint Hash);
internal record Pending(string Key, string Archive, bool Folder, Fingerprint? Next, string Stage);
internal sealed class Index
{
    public Dictionary<string, Fingerprint> CurrentFiles { get; set; } = new();
    public HashSet<string> Folders { get; set; } = new();
    public Dictionary<string, List<VersionCopy>> Versions { get; set; } = new();
    public Pending? Operation { get; set; }
    public DateOnly? LastAuto { get; set; }
    public string LastResult { get; set; } = "";

    public static Index Read(string path)
    {
        try
        {
            var index = JsonSerializer.Deserialize<Index>(File.ReadAllBytes(path)) ?? throw new JsonException();
            if (index.CurrentFiles.Keys.Concat(index.Folders).Concat(index.Versions.Keys).Any(k => !Valid(k)))
                throw new JsonException();
            return index;
        }
        catch (FileNotFoundException) { return new(); }
    }

    public void Save(string path) => Local.Save(path, JsonSerializer.SerializeToUtf8Bytes(this));
    public bool DoneToday(bool auto) => auto && LastAuto == DateOnly.FromDateTime(DateTime.Now);
}

internal sealed class Backup(Snapshot snapshot, ICloud cloud, Index index, Action save, Action<string> report)
{
    private readonly CloudTree tree = new(cloud);
    private readonly string batch = DateTime.Now.ToString("yyyy-MM-dd/HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..6];
    private int uploaded, changed, skipped, archived, trimmed;

    public async Task<string> Run(bool allowEmpty = false)
    {
        if (snapshot.Files.Count == 0 && index.CurrentFiles.Count > 0 && !allowEmpty)
            throw new BackupError("本地文件夹为空，已暂停归档。请检查磁盘后手动同步。");

        foreach (string dir in new[] { Current, History, Deleted }) await tree.Ensure(dir);
        string? resumed = index.Operation?.Key;
        if (index.Operation is not null) await Finish(index.Operation);
        foreach (string key in index.Versions.Keys) await Trim(key);

        // 已消失的整棵目录只移动一次，不会留下空目录或重复归档内部文件。
        foreach (var key in index.Folders.Except(snapshot.Directories).OrderBy(x => x.Length).ToArray())
        {
            if (!index.Folders.Contains(key)) continue;
            await Begin(new(key, $"{Deleted}/{batch}/{key}", true, null, ""));
        }
        foreach (string key in index.CurrentFiles.Keys.Except(snapshot.Files.Keys).ToArray())
            await Begin(new(key, $"{Deleted}/{batch}/{key}", false, null, ""));

        foreach (string key in snapshot.Directories.OrderBy(x => x.Length))
        {
            await tree.Ensure($"{Current}/{key}");
            if (index.Folders.Add(key)) save();
        }
        int n = 0;
        foreach (var (key, file) in snapshot.Files)
        {
            report($"正在核对 {++n}/{snapshot.Files.Count}　{key}");
            string path = $"{Current}/{key}";
            var remote = await tree.Find(path);
            var previous = index.CurrentFiles.GetValueOrDefault(key);
            if (remote != null && (previous == null || !remote.Matches(previous)))
                throw new BackupError($"网盘中有未确认的同名文件或内容已被改动，已停止覆盖。请检查 {path}");
            if (previous?.Sha256 == file.Hash.Sha256 && remote != null)
            {
                if (key != resumed || uploaded + changed == 0) skipped++;
                continue;
            }
            string version = remote == null ? "" : $"{History}/{batch}/{key}";
            string stage = $"{Parent(path)}/~nb-{Guid.NewGuid():N}.upload";
            await Begin(new(key, version, false, file.Hash, stage));
        }

        string summary = $"上传 {uploaded}，更新 {changed}，未变化 {skipped}，已删除归档 {archived}，清理旧版本 {trimmed}";
        index.LastResult = $"{DateTime.Now:yyyy-MM-dd HH:mm}　{summary}";
        save();
        return summary;
    }

    private async Task Begin(Pending op)
    {
        index.Operation = op;
        save();
        await Finish(op);
    }

    // 先保存本次要移动到的确切路径。进程被中断后按网盘实况接续，不再生成第二份历史。
    private async Task Finish(Pending op)
    {
        string path = $"{Current}/{op.Key}";
        if (!Valid(op.Key)) throw new BackupError("本地备份记录异常，已停止。");
        if (op.Next == null)
        {
            await ArchiveDeleted(op, path);
            index.Operation = null;
            save();
            return;
        }
        string stage = op.Stage;
        bool update = op.Archive != "";
        if (Parent(stage) != Parent(path) || !Valid(stage) || !Leaf(stage).StartsWith("~nb-", StringComparison.Ordinal) ||
            (update && (!op.Archive.StartsWith(History + "/", StringComparison.Ordinal) || !Valid(op.Archive))))
            throw new BackupError("更新记录中的目录异常，操作已暂停。");

        var staged = await tree.Find(stage);
        var next = op.Next;
        if (next.CloudTag == null)
        {
            if (staged != null)
            {
                // 随机暂存路径在上传前已持久化，可找回创建成功但丢失回执的那一次上传。
                next = await tree.ConfirmStage(stage, next, null);
            }
            else if (snapshot.Files.TryGetValue(op.Key, out var file) && file.Hash == next)
            {
                report($"正在上传　{op.Key}");
                next = await tree.Stage(stage, file);
            }
            else
            {
                index.Operation = null;
                save();
                return;
            }
            index.Operation = op with { Next = next };
            save();
        }
        else if (staged != null && !staged.Matches(next))
            throw new BackupError($"待确认的网盘文件内容有变，已停止。请检查 {stage}");

        VersionCopy? prior = null;
        if (update)
        {
            var old = index.CurrentFiles[op.Key];
            await tree.Ensure(Parent(op.Archive));
            if (await tree.Find(op.Archive) == null)
            {
                await tree.Verify(stage, next);
                await tree.Verify(path, old);
                await tree.Move(path, op.Archive);
            }
            var version = await tree.Verify(op.Archive, old);
            prior = new(op.Archive, version.Id, old);
        }
        if (await tree.Find(path) == null)
        {
            await tree.Verify(stage, next);
            await tree.Move(stage, path);
        }
        else if (await tree.Find(stage) != null)
            throw new BackupError($"网盘目标已被其他文件占用，已保留暂存文件。请检查 {path}");
        await tree.Verify(path, next);
        if (prior != null)
        {
            if (!index.Versions.TryGetValue(op.Key, out var versions))
                index.Versions.Add(op.Key, versions = new());
            versions.Add(prior);
            changed++;
            report($"已更新　{op.Key}　旧版存于 {op.Archive}");
        }
        else
        {
            uploaded++;
            report($"已上传　{op.Key}");
        }
        index.CurrentFiles[op.Key] = next;
        index.Operation = null;
        save();
        await Trim(op.Key);
    }

    private async Task Trim(string key)
    {
        if (!index.Versions.TryGetValue(key, out var versions)) return;
        while (versions.Count > 30)
        {
            var oldest = versions[0];
            if (!oldest.Path.EndsWith("/" + key, StringComparison.Ordinal))
                throw new BackupError("历史记录与文件名不符，已暂停清理。");
            await tree.RemoveVersion(oldest.Path, oldest.Id, oldest.Hash);
            versions.RemoveAt(0);
            save();
            trimmed++;
            report($"已清理最早的历史版本　{oldest.Path}");
        }
    }

    private async Task ArchiveDeleted(Pending op, string path)
    {
        if (!op.Archive.StartsWith(Deleted + "/", StringComparison.Ordinal) || !Valid(op.Archive))
            throw new BackupError("归档路径异常，已停止。");
        await tree.Ensure(Parent(op.Archive));
        if (await tree.Find(path) != null)
        {
            if (op.Folder ? snapshot.Directories.Contains(op.Key) : snapshot.Files.ContainsKey(op.Key)) return;
            await CheckTree(op.Key, path, op.Folder);
            snapshot.CheckMissing(op.Key, op.Folder);
            await tree.Move(path, op.Archive);
        }
        await CheckTree(op.Key, op.Archive, op.Folder);
        string prefix = op.Key + "/";
        var files = index.CurrentFiles.Keys.Where(k => k == op.Key || k.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        foreach (var key in files) index.CurrentFiles.Remove(key);
        index.Folders.RemoveWhere(k => k == op.Key || k.StartsWith(prefix, StringComparison.Ordinal));
        archived += files.Length;
        report($"本地已删除，网盘已归档　{op.Key}　→　{op.Archive}");
    }

    private async Task CheckTree(string key, string path, bool folder)
    {
        if (!folder)
        {
            await tree.Verify(path, index.CurrentFiles[key]);
            return;
        }
        if ((await tree.Find(path))?.Folder != true) throw new BackupError($"找不到网盘目录 {path}");
        var expected = index.Folders.Concat(index.CurrentFiles.Keys).Where(k => Parent(k) == key).ToArray();
        var entries = await tree.Children(path);
        if (expected.Length != entries.Count || expected.Any(k => !entries.ContainsKey(Leaf(k))))
            throw new BackupError($"网盘文件夹内有未确认的变化，已暂停归档。请检查 {path}");
        foreach (var child in expected) await CheckTree(child, $"{path}/{Leaf(child)}", index.Folders.Contains(child));
    }
}
