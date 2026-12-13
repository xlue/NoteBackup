using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace NoteBackup;

public partial class MainWindow : Window
{
    private Connection? connection;
    private bool running;
    private bool settingUp;
    private CancellationTokenSource? waiting;
    private bool configured;
    private HelpWindow? help;

    private readonly string authFile;
    private readonly string keysFile;
    private AppKeys saved = new("", "");
    private bool editing;
    internal Func<bool> ConfirmEdit { get; set; }
    internal Action<string> Launch { get; set; } = Authorization.Open;

    public MainWindow() : this(Local.Home) { }

    internal MainWindow(string home)
    {
        authFile = Path.Combine(home, "auth.dat");
        keysFile = Path.Combine(home, "keys.dat");
        ConfirmEdit = () => MessageBox.Show(this,
            "允许修改已保存的 AppKey 和 SecretKey 吗？新密钥授权成功前，原有备份连接保持不变。",
            "确认修改密钥", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        InitializeComponent();
        SourcePath.Text = Local.Source;
        Callback.Text = Authorization.Redirect;
        MaxHeight = SystemParameters.WorkArea.Height;
        try
        {
            connection = Connection.Read(authFile);
            saved = AppKeys.Read(keysFile, connection);
            ShowKeys();
            configured = connection != null && File.Exists(connection.IndexPath);
            Auto.IsChecked = !configured || Startup.Enabled;
            Display(connection == null || (connection.Expired && connection.Refresh == "") ||
                saved.Key != connection.AppKey || saved.Secret != connection.Secret);
        }
        catch (Exception e)
        {
            Display(true);
            Setup.IsEnabled = Action.IsEnabled = false;
            StatusMessage("读取设置失败，已保留原文件。" + Local.Message(e), true);
        }
        Loaded += async (_, _) =>
        {
            try
            {
                var local = await Task.Run(() => Snapshot.Scan(Local.Source));
                Stats.Text = $"{local.Files.Count} 个文件　{local.Size / 1048576.0:0.##} MB";
            }
            catch (Exception e) { Stats.Text = "暂时无法读取"; StatusMessage(Local.Message(e), true); }
        };
    }

    private AppKeys Input => new(AppKey.Text.Trim(), Secret.Password.Trim());

    private void ShowKeys()
    {
        editing = false;
        AppKey.Text = saved.Key;
        Secret.Password = saved.Secret;
        AppKey.IsReadOnly = saved.Key.Length > 0;
        Secret.IsEnabled = saved.Secret.Length == 0;
        EditKeys.Content = "修改密钥";
        EditKeys.Visibility = saved.Key == "" && saved.Secret == "" ? Visibility.Hidden : Visibility.Visible;
        CancelKeys.Visibility = Visibility.Collapsed;
        KeyHint.Text = saved.Complete ? "两项密钥已在本机加密保存并锁定。" : "填完每一项后自动加密保存并锁定。";
    }

    private bool SaveInput()
    {
        var input = Input;
        if (editing && !input.Complete)
        {
            StatusMessage("请填全两项密钥，或取消修改以保留原值。", true);
            return false;
        }
        bool changed = input != saved;
        if (changed)
        {
            try { input.Save(keysFile); }
            catch (Exception e)
            {
                StatusMessage("密钥未保存。" + Local.Message(e), true);
                return false;
            }
            saved = input;
            StatusMessage(saved.Complete ? "密钥已保存，可以前往百度授权。" : "请继续填写另一项密钥。");
        }
        if (editing || changed) ShowKeys();
        return true;
    }

    private void KeyLeft(object sender, RoutedEventArgs e)
    {
        if (!editing && !running) SaveInput();
    }

    private void EditClick(object sender, RoutedEventArgs e)
    {
        if (editing) { SaveInput(); return; }
        if (!ConfirmEdit()) return;
        editing = true;
        AppKey.IsReadOnly = false;
        Secret.IsEnabled = true;
        EditKeys.Content = "保存密钥";
        CancelKeys.Visibility = Visibility.Visible;
        KeyHint.Text = "保存后锁定，授权成功后切换连接。";
        AppKey.Focus();
    }

    private void CancelEdit(object sender, RoutedEventArgs e)
    {
        ShowKeys();
        StatusMessage("已取消修改，保留原密钥。");
    }

    private void Display(bool setup)
    {
        settingUp = setup;
        Setup.Visibility = setup ? Visibility.Visible : Visibility.Collapsed;
        Connected.Visibility = setup ? Visibility.Collapsed : Visibility.Visible;
        CloudTitle.Text = setup ? "连接百度网盘" : "百度网盘已连接";
        Manage.Content = setup ? "打开百度控制台" : "重新授权";
        Action.Content = setup ? "前往百度授权" : "立即备份并退出";
        if (setup)
        {
            StatusMessage(connection?.Expired == true ? "授权已过期，请重新连接。" : "授权后可核对网盘位置，首次备份时保存自动启动设置。");
            return;
        }
        Target.Text = "我的应用数据/" + connection!.Parent[6..] + "/" + Names.Root;
        Expires.Text = connection.Refresh == "" ? $"授权有效期至 {connection.Until.LocalDateTime:yyyy-MM-dd HH:mm}" : "授权临近到期时会自动续期。";
        var result = Index.Read(connection.IndexPath).LastResult;
        LastRun.Text = result == "" ? "尚未完成首次备份" : $"上次成功备份　{result}";
        StatusMessage("请确认以上网盘目录仅用于本机笔记备份。");
    }

    private void StatusMessage(string text, bool error = false)
    {
        Status.Text = text;
        Status.Foreground = error ? Brushes.Firebrick : new SolidColorBrush(Color.FromRgb(64, 83, 112));
    }

    private void AutoClick(object sender, RoutedEventArgs args)
    {
        if (!configured) return;
        try
        {
            Startup.Set(Auto.IsChecked == true);
            StatusMessage(Auto.IsChecked == true ? "已启用每日自动备份。" : "已关闭自动备份，仍可手动备份。");
        }
        catch (Exception e) { Auto.IsChecked = Startup.Enabled; StatusMessage(Local.Message(e), true); }
    }

    private async void Execute(object sender, RoutedEventArgs args)
    {
        if (running) return;
        if (settingUp && !SaveInput()) return;
        if (settingUp && !saved.Complete)
        {
            StatusMessage("请填写百度开放平台应用的 AppKey 和 SecretKey。", true);
            return;
        }
        bool close = false;
        running = true;
        Auto.IsEnabled = Action.IsEnabled = Setup.IsEnabled = Manage.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        try
        {
            if (settingUp)
            {
                StatusMessage("请在浏览器中登录百度，只保留默认的应用专属目录，5 分钟内有效。");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                waiting = timeout;
                var candidate = await Authorization.Connect(saved.Key, saved.Secret, Launch, Web.Client, timeout.Token);
                if (connection != null && connection.IndexPath != candidate.IndexPath &&
                    MessageBox.Show(this, $"将切换到新的账号或目录 {candidate.Parent.TrimEnd('/')}/{Names.Root}，今后将备份到这里。确认切换吗？",
                    "确认备份位置", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    Display(connection.Expired);
                    return;
                }
                candidate.Save(authFile);
                connection = candidate;
                configured = File.Exists(candidate.IndexPath);
                Display(false);
            }
            else
            {
                var progress = new Progress<string>(s => StatusMessage(s));
                bool Confirm() => Dispatcher.Invoke(() => MessageBox.Show(this,
                    "本地目录已空。要把之前备份的全部文件移入网盘「已删除」目录吗？", "确认归档",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
                Startup.Set(Auto.IsChecked == true);
                configured = true;
                connection = Connection.Read(authFile) ?? throw new BackupError("请重新连接网盘。");
                string result = await Task.Run(() => Program.Sync(connection, false, progress, Confirm));
                StatusMessage("备份完成　" + result);
                await Task.Delay(2200);
                close = true;
            }
        }
        catch (Exception e)
        {
            string message = Local.Message(e);
            StatusMessage(message, true);
            if (authFile == Local.KeyFile)
                try { Local.Log((settingUp ? "授权未完成　" : "手动备份未完成　") + message); } catch { }
        }
        finally
        {
            running = false;
            waiting = null;
            Busy.Visibility = Visibility.Hidden;
            Auto.IsEnabled = Action.IsEnabled = Setup.IsEnabled = Manage.IsEnabled = true;
            if (close) Close();
        }
    }

    private void OpenHelp(object sender, RoutedEventArgs args)
    {
        if (help == null)
        {
            help = new HelpWindow { Owner = this };
            help.Resources[typeof(System.Windows.Controls.Button)] = Resources[typeof(System.Windows.Controls.Button)];
            help.Closed += (_, _) => help = null;
            help.Show();
        }
        if (help.WindowState == WindowState.Minimized) help.WindowState = WindowState.Normal;
        help.Activate();
    }

    private void ManageClick(object sender, RoutedEventArgs args)
    {
        try
        {
            if (settingUp) Authorization.Open(Authorization.ConsoleUrl);
            else Display(true);
        }
        catch (Exception e) { StatusMessage(Local.Message(e), true); }
    }

    private void CopyAddress(object sender, RoutedEventArgs args)
    {
        try { Clipboard.SetText(Authorization.Redirect); StatusMessage("已复制授权回调地址。"); }
        catch { Callback.SelectAll(); StatusMessage("请手动复制回调地址。"); }
    }

    private void OpenLog(object sender, RoutedEventArgs args)
    {
        try
        {
            if (File.Exists(Local.LogFile)) Authorization.Open(Local.LogFile);
            else StatusMessage("暂时没有同步记录。");
        }
        catch (Exception e) { StatusMessage(Local.Message(e), true); }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (running && waiting == null)
        {
            e.Cancel = true;
            StatusMessage("正在完成备份，请稍候。");
        }
        else if (waiting != null) waiting.Cancel();
        else if (settingUp && Setup.IsEnabled && Input != saved)
        {
            var choice = editing ? MessageBox.Show(this, "关闭前保存修改后的密钥吗？选择“否”将保留原密钥。",
                "保存密钥", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) : MessageBoxResult.Yes;
            e.Cancel = choice == MessageBoxResult.Cancel || (choice == MessageBoxResult.Yes && !SaveInput());
        }
        base.OnClosing(e);
    }
}
