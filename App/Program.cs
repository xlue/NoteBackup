using Microsoft.Win32;
using System.Windows;
using Forms = System.Windows.Forms;

namespace NoteBackup;

internal static class Startup
{
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string Name = "NoteBackup";
    internal static string Command => $"\"{Environment.ProcessPath}\" --auto";
    internal static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string;
        }
    }

    internal static void Set(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        SetValue(key, enable);
    }

    internal static void SetValue(RegistryKey key, bool enable)
    {
        if (enable) key.SetValue(Name, Command);
        else key.DeleteValue(Name, false);
        if ((key.GetValue(Name) as string) != (enable ? Command : null))
            throw new BackupError("未能保存开机启动设置，请检查系统权限。");
    }
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool auto = args.SequenceEqual(new[] { "--auto" });
        if (args.Length > 0 && !auto) return 1;
        using var single = new Mutex(true, @"Local\NoteBackup_4CE65A08", out bool first);
        if (!first)
        {
            if (!auto) MessageBox.Show("笔记备份已在运行。", "笔记备份");
            return 0;
        }
        try
        {
            if (!Local.LoadSource(Local.Home, auto ? null : ChooseSource)) return auto ? 2 : 0;
            if (!auto) return new Application().Run(new MainWindow());
            var auth = Connection.Read(Local.KeyFile);
            if (auth == null) return 2;
            if (Index.Read(auth.IndexPath).DoneToday(true)) return 0;
            System.Threading.Thread.Sleep(12000);
            Sync(auth, true, null).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            var message = Local.Message(ex);
            try { Local.Log("备份未完成　" + message); } catch { }
            if (!auto) MessageBox.Show(message, "笔记备份");
            else
            {
                using var icon = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Warning, Visible = true };
                icon.ShowBalloonTip(6000, "笔记备份未完成", message, Forms.ToolTipIcon.Warning);
                Forms.Application.DoEvents();
                Thread.Sleep(6500);
            }
            return 1;
        }
    }

    private static string? ChooseSource()
    {
        var dialog = new OpenFolderDialog { Title = "选择要备份的笔记文件夹", Multiselect = false };
        if (dialog.ShowDialog() != true) return null;
        return MessageBox.Show($"将备份以下文件夹中的全部内容，包括子目录和隐藏文件。\n\n{dialog.FolderName}\n\n保存这个选择吗？",
            "确认备份目录", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes
            ? dialog.FolderName : null;
    }

    internal static async Task<string> Sync(Connection auth, bool auto, IProgress<string>? progress,
        Func<bool>? confirmEmpty = null)
    {
        var index = Index.Read(auth.IndexPath);
        if (index.DoneToday(auto)) return index.LastResult;
        Local.Log(auto ? "开始每日备份" : "开始手动备份");
        progress?.Report("正在读取本地笔记…");
        var snapshot = Snapshot.Scan(Local.Source);
        bool allowEmpty = !auto && snapshot.Files.Count == 0 && index.CurrentFiles.Count > 0 &&
            confirmEmpty?.Invoke() == true;
        auth = await Authorization.Renew(auth, Web.Client, Local.KeyFile);
        void Save() => index.Save(auth.IndexPath);
        void Report(string message)
        {
            progress?.Report(message);
            if (!message.StartsWith("正在核对", StringComparison.Ordinal)) Local.Log(message);
        }
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (await Authorization.Account(Web.Client, auth.Token, default) != auth.Account)
                    throw new BackupError("网盘账号发生了变化，请重新连接。");
                var cloud = new Baidu(Web.Client, auth.Token, auth.Parent);
                var backup = new Backup(snapshot, cloud, index, Save, Report);
                var summary = await backup.Run(allowEmpty);
                if (auto) index.LastAuto = DateOnly.FromDateTime(DateTime.Now);
                Save();
                Report($"备份完成　{summary}");
                return summary;
            }
            catch (Exception e) when (attempt < 2 && e is HttpRequestException or TaskCanceledException)
            {
                Report("网络连接中断，稍后重新核对备份进度…");
                await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 12 : 30));
                index = Index.Read(auth.IndexPath);
            }
        }
    }
}
