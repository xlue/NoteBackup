using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace NoteBackup;

public partial class HelpWindow : Window
{
    private readonly string[][] chapters;
    private static readonly Brush Blue = new SolidColorBrush(Color.FromRgb(31, 85, 178));
    private static readonly Brush Pale = new SolidColorBrush(Color.FromRgb(241, 246, 253));

    internal static string ReadGuide()
    {
        using var reader = new StreamReader(typeof(HelpWindow).Assembly.GetManifestResourceStream("NoteBackup.HELP.md")!);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Trim();
    }

    public HelpWindow()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        var sections = ReadGuide().Split("\n## ");
        Title = sections[0].Trim().TrimStart('#', ' ');
        chapters = sections.Skip(1).Select(section => section.Trim().Split("\n\n", StringSplitOptions.RemoveEmptyEntries)).ToArray();
        Chapters.ItemsSource = chapters.Select(section => section[0]).ToArray();
        Chapters.SelectedIndex = 0;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void SelectChapter(object sender, SelectionChangedEventArgs args)
    {
        int index = Chapters.SelectedIndex;
        if (index < 0) return;
        var content = chapters[index];
        Heading.Text = content[0];
        Previous.IsEnabled = index > 0;
        Next.Content = index == chapters.Length - 1 ? "关闭" : "下一步";
        Feedback.Text = $"第 {index + 1} / {chapters.Length} 节";
        Article.Children.Clear();
        foreach (var block in content.Skip(1))
        {
            if (block.StartsWith("```text\n") && block.EndsWith("\n```"))
                Article.Children.Add(Snippet(block[8..^4]));
            else if (block.StartsWith("### "))
                Article.Children.Add(new TextBlock { Text = block[4..], FontSize = 16, FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 5, 0, 7), TextWrapping = TextWrapping.Wrap });
            else Article.Children.Add(Paragraph(block));
        }
        Page.ScrollToTop();
    }

    private TextBlock Paragraph(string block)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 25, Margin = new Thickness(0, 0, 0, 12) };
        int offset = 0;
        foreach (Match match in Regex.Matches(block, @"\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\((https://(?:help|pan)\.baidu\.com/[^)]+)\)"))
        {
            if (match.Index > offset) text.Inlines.Add(block[offset..match.Index]);
            var g = match.Groups;
            if (g[1].Success) text.Inlines.Add(new Bold(new Run(g[1].Value)));
            else if (g[2].Success) text.Inlines.Add(new Run(g[2].Value) { Background = Pale, Foreground = Blue });
            else
            {
                string url = g[4].Value;
                var link = new Hyperlink(new Run(g[3].Value)) { Foreground = Blue, ToolTip = url, Cursor = Cursors.Hand };
                link.Click += (_, _) => Open(url);
                text.Inlines.Add(link);
            }
            offset = match.Index + match.Length;
        }
        if (offset < block.Length) text.Inlines.Add(block[offset..]);
        return text;
    }

    private Border Snippet(string value)
    {
        var row = new DockPanel();
        var input = new TextBox { Text = value, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        string label = value == Authorization.Redirect ? "回调地址" : value.Length > 12 ? "应用描述" : "应用名称";
        AutomationProperties.SetName(input, label);
        var button = new Button { Content = "复制", Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Background = Brushes.White, Foreground = Blue, FontSize = 13 };
        AutomationProperties.SetName(button, "复制" + label);
        button.Click += (_, _) =>
        {
            try { Clipboard.SetText(value); Feedback.Text = "已复制" + label; }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                input.Focus();
                input.SelectAll();
                Feedback.Text = "按 Ctrl+C 复制";
            }
        };
        DockPanel.SetDock(button, Dock.Right);
        row.Children.Add(button);
        row.Children.Add(input);
        return new Border { Child = row, Background = Pale, CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 14), Padding = new Thickness(10, 9, 10, 9) };
    }

    private void Open(string url)
    {
        try { Authorization.Open(url); }
        catch (Exception) { Feedback.Text = "无法打开默认浏览器。"; }
    }

    private void OpenConsole(object sender, RoutedEventArgs args) => Open(Authorization.ConsoleUrl);
    private void GoBack(object sender, RoutedEventArgs args) => Chapters.SelectedIndex--;
    private void GoNext(object sender, RoutedEventArgs args)
    {
        if (Chapters.SelectedIndex == chapters.Length - 1) Close();
        else Chapters.SelectedIndex++;
    }
}
