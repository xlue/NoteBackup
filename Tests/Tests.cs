using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using static NoteBackup.Names;

namespace NoteBackup.Tests;

internal static class Tests
{
    private static int passed;
    private static readonly string Workspace = Path.Combine(Environment.CurrentDirectory, "obj", "check-" + Guid.NewGuid().ToString("N"));
    private static readonly string Source = Path.Combine(Workspace, "源");
    private static readonly string State = Path.Combine(Workspace, "manifest.json");
    private static readonly CloudStub Disk = new();
    private static Index Read() => Index.Read(State);
    private static void Write(string name, string text) => File.WriteAllText(Path.Combine(Source, name), text);
    private static string Hash(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));

    [STAThread]
    static void Main(string[] args)
    {
        Directory.CreateDirectory(Source);
        var settings = Path.Combine(Workspace, "settings");
        Check(!Local.LoadSource(settings, null) && !Local.LoadSource(settings, () => null) &&
            !Directory.Exists(settings), "自动运行和取消选择均不创建配置");
        CheckInvalidFolder(settings);
        Check(Local.LoadSource(settings, () => Source) && Local.Source == Source, "首次确认笔记目录");
        Check(Local.LoadSource(settings, null) && Local.Source == Source &&
            !Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(settings, "source.dat"))).Contains(Source),
            "加密保存路径，自动运行读取原目录");
        if (args.Contains("--scan"))
        {
            Write("示例.md", "第一篇笔记");
            RealSnapshot().GetAwaiter().GetResult();
            File.Delete(Path.Combine(Source, "示例.md"));
        }
        FileChecks().GetAwaiter().GetResult();
        NetworkChecks().GetAwaiter().GetResult();
        SystemChecks();
        if (args.Contains("--preview")) Render();
        Console.WriteLine($"{passed} 项通过");
    }

    static void CheckInvalidFolder(string settings)
    {
        try { Local.LoadSource(settings, () => Workspace); throw new Exception("不能备份设置目录"); }
        catch (BackupError) { Check(!Directory.Exists(settings), "拒绝包含本机配置的目录"); }
    }

    static void Check(bool valid, string title)
    {
        if (!valid) throw new Exception("失败 " + title);
        Console.WriteLine($"通过 {++passed:D2}　{title}");
    }

    static async Task Reject<T>(Func<Task> action, string title) where T : Exception
    {
        try { await action(); }
        catch (T) { Check(true, title); return; }
        throw new Exception("未能阻止 " + title);
    }

    static Task<string> Run(bool allowEmpty = false)
    {
        var index = Read();
        return new Backup(Snapshot.Scan(Source), Disk, index, () => index.Save(State), _ => { }).Run(allowEmpty);
    }

    static async Task FileChecks()
    {
        Directory.CreateDirectory(Path.Combine(Source, "工作", "空目录"));
        Directory.CreateDirectory(Path.Combine(Source, "个人"));
        const string key = "工作/笔记.md";
        const string file = Current + "/" + key;
        const string other = "个人/笔记.md";
        Write(key, "记录0");
        Write(other, "另一份");
        await Run();
        Check(Disk.Uploads == 2 && Disk.Items[Current + "/工作/空目录"].Folder &&
            Disk.Items[file].CloudTag == "pan-" + Hash("记录0") && Read().Versions.Count == 0, "首次上传、空目录与同名路径隔离");
        File.SetLastWriteTime(Path.Combine(Source, key), DateTime.Now.AddDays(-2));
        await Run();
        Check(Disk.Uploads == 2 && Disk.Moves == 2, "只改时间戳不重复上传");
        Write(key, "未同步的编辑");
        Write(key, "记录1");
        await Run();
        Check(Read().Versions[key].Single().Hash.Md5 == Hash("记录0"), "多次编辑只保留一次同步前的内容");
        for (int n = 2; n <= 30; n++)
        {
            Write(key, $"记录{n}");
            await Run();
        }
        Check(Read().Versions[key].Count == 30 && Disk.Removed == 0, "第 30 个版本不会提前清理");
        Write(key, "记录31");
        Disk.FailBeforeDelete = true;
        await Reject<IOException>(() => Run(), "清理失败可识别");
        Check(Read().Versions[key].Count == 31 && Disk.Items[file].CloudTag == "pan-" + Hash("记录31"), "先保住新旧内容再清理");
        Disk.FailBeforeDelete = false;
        await Run();
        var history = Read().Versions[key];
        Check(history.Count == 30 && history.Select(v => Disk.Items[v.Path].CloudTag).SequenceEqual(
            Enumerable.Range(1,30).Select(i => "pan-" + Hash($"记录{i}"))) && Disk.Removed == 1, "第 31 次变化只清理最旧版本，重启后准确保留 30 个");
        Check(!Read().Versions.ContainsKey(other) && Disk.Items[Current + "/" + other].CloudTag == "pan-" + Hash("另一份"), "同名文件历史互相独立");
        Write(key, "记录32");
        Disk.FailUpload = true;
        await Reject<IOException>(() => Run(), "上传中断能被发现");
        Check(Disk.Items[file].CloudTag == "pan-" + Hash("记录31") && Read().Operation != null, "上传中断不影响原文件，保存进度");
        Disk.FailUpload = false;
        Disk.FailMoveAfterWrite = true;
        await Reject<IOException>(() => Run(), "移动后回执丢失");
        Disk.FailMoveAfterWrite = false;
        await Run();
        Check(Read().Versions[key].Count == 30 && Read().Versions[key].Last().Hash.Md5 == Hash("记录31") &&
            Disk.Items[file].CloudTag == "pan-" + Hash("记录32") && Read().Operation == null && Disk.Removed == 2, "恢复更新不重复归档");
        File.Delete(Path.Combine(Source, key));
        Disk.FailMoveAfterWrite = true;
        await Reject<IOException>(() => Run(), "删除归档回执丢失");
        Disk.FailMoveAfterWrite = false;
        await Run();
        var archive = Disk.Items.Keys.Single(k => k.StartsWith(Deleted + "/") && k.EndsWith(key));
        Check(!Disk.Items.ContainsKey(file) && Disk.Items[archive].CloudTag == "pan-" + Hash("记录32"), "删除归档保留原路径并可恢复中断");
        Write(key, "再建");
        await Run();
        File.Delete(Path.Combine(Source, key));
        await Run();
        Check(Disk.Items.Keys.Count(k => k.StartsWith(Deleted + "/") && k.EndsWith(key)) == 2 &&
            Disk.Items.ContainsKey(archive), "同日重建再删除不覆盖已删除文件");
        Write(key, "目录测试");
        await Run();
        Directory.Move(Path.Combine(Source, "工作"), Path.Combine(Workspace, "移出"));
        await Run();
        Check(!Disk.Items.ContainsKey(Current + "/工作") && Disk.Items.Any(pair => pair.Key.StartsWith(Deleted + "/") &&
            pair.Key.EndsWith(key) && pair.Value.CloudTag == "pan-" + Hash("目录测试")), "整个子目录连同笔记归档");
        File.Delete(Path.Combine(Source, other));
        await Reject<BackupError>(() => Run(), "自动任务遇到空根目录不归档");
        Check(Disk.Items.ContainsKey(Current + "/" + other), "空目录保护保留网盘文件");
        await Run(true);
        Check(!Disk.Items.ContainsKey(Current + "/" + other) && Disk.Items.ContainsKey(archive), "手动确认后才允许清空当前文件，归档仍在");
        Write(other, "冲突验证");
        await Run();
        var original = Disk.Items[Current + "/" + other];
        Disk.Items[Current + "/" + other] = original with { CloudTag = "changed" };
        await Reject<BackupError>(() => Run(), "云端文件改变时禁止盲目覆盖");
        Disk.Items[Current + "/" + other] = original;
        Write("新文件.md", "新上传");
        Disk.FailMoveAfterWrite = true;
        await Reject<IOException>(() => Run(), "新文件已经改为正式文件名但回执丢失");
        Disk.FailMoveAfterWrite = false;
        int before = Disk.Uploads;
        await Run();
        Check(Disk.Uploads == before && Read().CurrentFiles["新文件.md"].CloudTag == "pan-" + Hash("新上传"),
            "初次上传回执丢失后无需重复上传");
        File.Delete(Path.Combine(Source, "新文件.md"));
        Directory.CreateDirectory(Path.Combine(Source, "新文件.md"));
        await Run();
        Check(Disk.Items[Current + "/新文件.md"].Folder && Disk.Items.Any(p => p.Key.StartsWith(Deleted + "/") &&
            p.Value.CloudTag == "pan-" + Hash("新上传")), "文件换成同名文件夹时先归档旧文件");
        using (File.Open(Path.Combine(Source, other), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Reject<BackupError>(() => Run(), "文件被独占时整轮暂停");
        Directory.Move(Source, Path.Combine(Workspace, "离线"));
        await Reject<BackupError>(() => Run(), "源目录不存在时不写网盘");
        var oldest = Read().Versions[key][0];
        await Reject<BackupError>(() => new CloudTree(Disk).RemoveVersion(archive, oldest.Id, oldest.Hash), "清理入口拒绝已删除区");
        await Reject<BackupError>(() => new CloudTree(Disk).RemoveVersion(oldest.Path, "unrelated", oldest.Hash), "历史文件标识不一致时不删除");
    }

    static async Task NetworkChecks()
    {
        var handler = new FakeHttp();
        using var http = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        Task browser = Task.CompletedTask;
        async Task Launch(string url)
        {
            var auth = new Uri(url);
            var q = HttpUtility.ParseQueryString(auth.Query);
            string state = handler.ExpectedState = q["state"]!;
            Check(q["show_dir"] == "1" && q["redirect_uri"] == Authorization.Redirect &&
                !url.Contains("sample_secret") && state.Length == 64, "授权页只使用应用标识、目录权限和随机校验值");
            using var loopback = new HttpClient(new HttpClientHandler { UseProxy = false });
            var invalid = await loopback.GetAsync(Authorization.Redirect + "?code=sample&state=bad", timeout.Token);
            Check((int)invalid.StatusCode == 400, "本机回调拒绝不匹配的授权请求");
            await loopback.GetStringAsync(Authorization.Redirect + "?code=sample&state=" + state, timeout.Token);
        }
        var auth = await Authorization.Connect("app", "sample_secret", uri => browser = Launch(uri), http, timeout.Token);
        await browser;
        Check(auth.Parent == "/apps/备份" && auth.Account == "593" && !auth.Expired, "本机 OAuth 回调与模拟换取凭据、识别账号");
        var authFile = Path.Combine(Workspace, "auth.dat");
        auth.Save(authFile);
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(authFile)).Contains(auth.Token) && Connection.Read(authFile) == auth,
            "Windows 用户凭据加密回读");
        Check((auth with { Account = "594" }).IndexPath != auth.IndexPath && (auth with { Parent = "/" }).IndexPath != auth.IndexPath,
            "账号或授权目录改变时隔离进度");
        var renewed = await Authorization.Renew(auth, http, authFile);
        Check(renewed.Refresh == "rotated" && renewed.Token == "renewed" && Connection.Read(authFile) == renewed &&
            await Authorization.Renew(renewed, http, authFile) == renewed, "到期前续期并保存新凭据，避免重复使用一次性令牌");
        var api = new Baidu(http, auth.Token, auth.Parent);
        var temp = Path.Combine(Workspace, "分片.bin");
        File.WriteAllBytes(temp, RandomNumberGenerator.GetBytes(SourceFile.BlockSize + 7));
        var file = SourceFile.Read(temp, new byte[SourceFile.BlockSize]);
        await api.Upload(Current + "/A +中文.md", file);
        Check(handler.Parts.SequenceEqual(new[] { 1, 0 }) && handler.UploadedPath == "/apps/备份/" + Current + "/A +中文.md",
            "4 MiB 分片、按需上传、中文与特殊字符编码");
        handler.BadBlock = true;
        await Reject<BackupError>(() => api.Upload(Current + "/bad", file), "分片摘要错误时终止合并");
        handler.BadBlock = false;
        handler.BadHost = true;
        await Reject<BackupError>(() => api.Upload(Current + "/badhost", file), "网盘返回非百度上传地址时停止");
        handler.Instant = true;
        int parts = handler.Parts.Count;
        await api.Upload(Current + "/快传", file);
        Check(handler.Parts.Count == parts, "命中秒传后跳过分片");
        handler.Transient = true;
        Check((await api.List(Current)).Count == 1002 && handler.ListingCalls == 3, "临时网络错误重试与目录分页");
        const string symbol = "🌐 文档📘.md";
        const string encoded = "[U+1F310] 文档[U+1F4D8].md";
        Check(Baidu.EncodePath(symbol) == encoded && Baidu.DecodeName(encoded) == symbol &&
            Baidu.EncodePath(encoded) != encoded && Baidu.DecodeName(Baidu.EncodePath(encoded)) == encoded,
            "表情符号可逆转义，原有同形文本不冲突");
        await api.Move(Current + "/temp", Current + "/" + symbol);
        using (var rename = System.Text.Json.JsonDocument.Parse(handler.LastFileList!))
            Check(rename.RootElement[0].Text("newname") == encoded, "暂存文件使用兼容名完成重命名");
        await api.Move(Current + "/" + symbol, History + "/📘/" + symbol);
        using (var move = System.Text.Json.JsonDocument.Parse(handler.LastFileList!))
            Check(move.RootElement[0].Text("path").EndsWith("/" + encoded) &&
                move.RootElement[0].Text("dest").EndsWith("/[U+1F4D8]") &&
                move.RootElement[0].Text("newname") == encoded, "历史归档的源、目标和名称一致");
        handler.InvalidName = true;
        try { await api.Move(Current + "/temp", Current + "/bad"); throw new Exception("未识别错误码"); }
        catch (BackupError e) { Check(e.Message.Contains("-7") && e.Message.Contains("文件名"), "错误 12 显示单个文件的失败原因"); }
        handler.InvalidName = false;
        handler.ItemError = true;
        await Reject<BackupError>(() => api.Move(Current + "/a", Deleted + "/a"), "识别外层成功但单个文件失败");
        await Reject<BackupError>(() => api.DeleteHistory(Deleted + "/a"), "网盘接口拒绝清理归档文件");
        await Reject<BackupError>(() => api.DeleteHistory(History + "/../a"), "拒绝相对路径越界");
        Check(!Local.Message(new HttpRequestException("secret=abc")).Contains("abc"), "错误消息不会暴露请求密钥");
    }

    static void SystemChecks()
    {
        var state = new Index { LastAuto = DateOnly.FromDateTime(DateTime.Now) };
        Check(state.DoneToday(true) && !state.DoneToday(false), "每日自动任务去重，手动同步不受限制");
        string child = @"Software\NoteBackupTests-" + Guid.NewGuid().ToString("N");
        using (var key = Registry.CurrentUser.CreateSubKey(child))
        {
            Startup.SetValue(key, true);
            Check((string?)key.GetValue(Startup.Name) == $"\"{Environment.ProcessPath}\" --auto", "自动启动参数和带空格路径");
            Startup.SetValue(key, false);
            Check(key.GetValue(Startup.Name) == null, "关闭自动启动只移除本程序项");
        }
        Registry.CurrentUser.DeleteSubKey(child);
    }

    static async Task RealSnapshot()
    {
        var data = Snapshot.Scan(Local.Source);
        var mock = new CloudStub();
        var index = new Index();
        await new Backup(data, mock, index, () => { }, _ => { }).Run();
        var next = Snapshot.Scan(Local.Source);
        await new Backup(next, mock, index, () => { }, _ => { }).Run();
        Check(mock.Uploads == data.Files.Count && mock.Moves == data.Files.Count && index.Folders.Count == data.Directories.Count &&
            index.CurrentFiles.All(p => next.Files[p.Key].Hash.Sha256 == p.Value.Sha256),
            $"示例目录只读扫描 {data.Files.Count} 文件、{data.Directories.Count} 目录、{data.Size} 字节，模拟网盘第二次零上传");
    }

    static void Render()
    {
        var app = new Application();
        var window = new MainWindow(Path.Combine(Workspace, "ui"));
        var panel = (FrameworkElement)window.Content;
        var size = new Size(586, 632);
        panel.Measure(size);
        panel.Arrange(new Rect(size));
        panel.UpdateLayout();
        var image = new RenderTargetBitmap(586,632,96,96,PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var canvas = background.RenderOpen()) canvas.DrawRectangle(window.Background,null,new Rect(size));
        image.Render(background);
        image.Render(panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create("preview.png");
        encoder.Save(file);
        Check(window.Callback.Text == Authorization.Redirect && window.Action.IsEnabled && window.Secret.Password == "",
            "授权窗口、回调地址和初始操作状态");
        window.Action.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Check(window.Status.Text.Contains("请填写") && window.Action.IsEnabled, "空密钥拦截与提示");
        Check(window.Guide.TranslatePoint(new Point(), panel).X >= window.Manage.TranslatePoint(
            new Point(window.Manage.ActualWidth, 0), panel).X && window.Guide.ActualWidth < 62 &&
            window.Guide.ActualHeight <= window.Manage.ActualHeight, "帮助按钮紧邻控制台右侧，尺寸小于主按钮");
        var manual = HelpWindow.ReadGuide();
        Check(manual.Contains("开发者实名认证") && manual.Contains("应用图标") && manual.Contains("应用分类") &&
            manual.Contains("立即创建") && manual.Contains("user not auth ,not allow create"), "帮助覆盖创建表单和开发者认证报错");
        Check(manual.Contains(Authorization.ConsoleUrl) && manual.Contains(Authorization.Redirect) &&
            window.SourcePath.Text == Local.Source && manual.Contains(Names.Root) && manual.Contains("30 份"),
            "界面显示选定目录，内嵌帮助与网盘位置、控制台、回调地址及版本数一致");
        var help = new HelpWindow();
        var doc = (FrameworkElement)help.Content;
        var values = new List<string>();
        var links = new List<string>();
        Check(help.Chapters.Items.Count == 8 && !help.Previous.IsEnabled, "帮助目录和首节状态");
        for (int i = 0; i < help.Chapters.Items.Count; i++)
        {
            if (i > 0) help.Next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (help.Chapters.SelectedIndex != i || help.Heading.Text != help.Chapters.Items[i].ToString())
                throw new Exception("章节没有同步切换");
            foreach (var border in help.Article.Children.OfType<Border>())
            {
                var row = (DockPanel)border.Child;
                var box = row.Children.OfType<TextBox>().Single();
                if (!box.IsReadOnly || row.Children.OfType<Button>().Single().Content.ToString() != "复制")
                    throw new Exception("复制面板内容缺失");
                values.Add(box.Text);
            }
            links.AddRange(help.Article.Children.OfType<TextBlock>().SelectMany(t => t.Inlines.OfType<Hyperlink>())
                .Select(l => l.ToolTip.ToString()!));
            foreach (var frame in new[] { new Size(804, 590), new Size(572, 390) })
            {
                doc.Measure(frame);
                doc.Arrange(new Rect(frame));
                doc.UpdateLayout();
                if (help.Page.ScrollableWidth != 0 || help.Article.ActualWidth <= 0 || help.Article.Children.Count == 0)
                    throw new Exception("帮助文章排版异常");
            }
        }
        Check(help.Next.Content.ToString() == "关闭" && links.Count == 9 && links.Contains(Authorization.ConsoleUrl) &&
            links.Contains("https://help.baidu.com/question?class=792&id=1002099&prod_id=257"),
            "逐节切换、两种窗口宽度、外部浏览器链接和末节状态");
        Check(values.Count == 3 && values[0].Length <= 12 && values[1].Length >= 30 &&
            values[2] == Authorization.Redirect, "名称、描述和精确回调地址的复制内容");
        help.Previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(help.Heading.Text.Contains("排查"), "上一步返回报错处理");
        help.Close();
        KeyChecks(window);
        window.Close();
        app.Shutdown();
    }

    static void KeyChecks(MainWindow window)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var path = Path.Combine(Workspace, "ui", "keys.dat");
        window.AppKey.Text = " test-app-key ";
        window.AppKey.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
        Check(window.AppKey.IsReadOnly && window.Secret.IsEnabled && AppKeys.Read(path, null).Key == "test-app-key",
            "首次填写单项后离开输入框即保存锁定");
        window.Secret.Password = "test-secret-value";
        window.Launch = _ => throw new BackupError("模拟授权失败");
        Click(window.Action);
        Check(window.Status.Text == "模拟授权失败" && window.Secret.Password == "test-secret-value" &&
            !window.Secret.IsEnabled && window.AppKey.IsReadOnly, "授权中断保留两项并锁定");
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("test-secret-value"), "本地密钥文件没有明文");
        var next = new MainWindow(Path.Combine(Workspace, "ui"));
        Check(next.Secret.Password == "test-secret-value" && next.AppKey.Text == "test-app-key" && !next.Secret.IsEnabled,
            "未授权重开自动恢复密钥");
        next.ConfirmEdit = () => false;
        Click(next.EditKeys);
        Check(next.AppKey.IsReadOnly && !next.Secret.IsEnabled, "拒绝修改时保持锁定");
        next.ConfirmEdit = () => true;
        Click(next.EditKeys);
        Check(!next.AppKey.IsReadOnly && next.Secret.IsEnabled, "确认后解锁");
        next.Secret.Password = "";
        Click(next.EditKeys);
        Check(AppKeys.Read(path, null).Secret == "test-secret-value", "空值不能覆盖已存密钥");
        Click(next.CancelKeys);
        Check(next.Secret.Password == "test-secret-value" && !next.Secret.IsEnabled, "取消修改恢复原值");
        Click(next.EditKeys);
        next.Secret.Password = "updated";
        Click(next.EditKeys);
        Check(AppKeys.Read(path, null).Secret == "updated" && !next.Secret.IsEnabled, "修改保存后重新锁定");
        next.Close();
        var dir = Path.Combine(Workspace, "legacy");
        var auth = Path.Combine(dir, "auth.dat");
        var old = new Connection("token", DateTimeOffset.UtcNow.AddDays(1), "/apps/test", "test", "old", "original", "refresh");
        old.Save(auth);
        var legacy = new MainWindow(dir);
        Click(legacy.Manage);
        Check(legacy.Secret.Password == "original" && legacy.AppKey.IsReadOnly, "旧版授权文件自动回填锁定");
        legacy.ConfirmEdit = () => true;
        Click(legacy.EditKeys);
        legacy.AppKey.Text = "new";
        legacy.Launch = _ => throw new OperationCanceledException();
        Click(legacy.Action);
        Check(Connection.Read(auth) == old && AppKeys.Read(Path.Combine(dir, "keys.dat"), old).Key == "new",
            "重新授权取消保留新密钥和原有连接");
        legacy.Close();
        var freshDir = Path.Combine(Workspace, "closing");
        var fresh = new MainWindow(freshDir);
        fresh.Secret.Password = "before-close";
        fresh.Close();
        Check(AppKeys.Read(Path.Combine(freshDir, "keys.dat"), null).Secret == "before-close", "首次输入后直接关闭也会保存");
    }
}
