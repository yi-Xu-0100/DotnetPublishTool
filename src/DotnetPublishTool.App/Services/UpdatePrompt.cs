using System.Windows;
using System.Windows.Controls;

namespace DotnetPublishTool.App.Services;

internal static class UpdatePrompt
{
    internal sealed record Choice(bool Accept, bool IgnoreVersion = false, bool SuppressAll = false);

    public static Choice OfferRelease(string version, bool canDownload, CancellationToken token) => Show(
        "发现新版 " + version,
        canDownload ? "可下载并校验与当前安装方式相同的官方附件。" : "此构建只能从官方发布页手动更新。",
        canDownload ? "下载并校验" : "打开官方发布页", "稍后", token, showPreferences: true);

    internal static string DownloadInstructions(string? channel) => channel == "msi"
        ? "请关闭本工具，再从下载目录手动运行 MSI。"
        : "请关闭本工具，再自行解压 ZIP 并启动新版。";

    public static bool OfferFolder(string path, string? channel, CancellationToken token) => Show("附件已通过 SHA-256 校验",
        DownloadInstructions(channel) + Environment.NewLine + path, "打开目录", "关闭", token).Accept;

    internal static bool OfferInstall(string path, CancellationToken token) => Show("附件已通过 SHA-256 校验",
        "安装时会请求 Windows 授权。交接就绪后本工具将退出，安装完成并确认新版后会自动重开。"
        + Environment.NewLine + path, "现在安装并重启软件", "稍后", token).Accept;

    private static Choice Show(string title, string message, string accept, string cancel, CancellationToken token, bool showPreferences = false)
    {
        if (token.IsCancellationRequested) return new(false);
        var window = new Window
        {
            Title = title,
            Width = 530,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Application.Current.MainWindow,
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var ignore = new CheckBox { Content = "不再自动提醒这个版本", Margin = new Thickness(0, 12, 0, 0) };
        var suppress = new CheckBox { Content = "永不自动提醒（仍可检测和手动下载）", Margin = new Thickness(0, 6, 0, 0) };
        if (showPreferences) { panel.Children.Add(ignore); panel.Children.Add(suppress); }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        var later = new Button { Content = cancel, IsCancel = true, IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var yes = new Button { Content = accept, MinWidth = 100 };
        yes.Click += (_, _) => window.DialogResult = true;
        buttons.Children.Add(later);
        buttons.Children.Add(yes);
        panel.Children.Add(buttons);
        window.Content = panel;
        using var cancellation = token.Register(() => window.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (window.IsVisible) window.Close();
        })));
        var accepted = window.ShowDialog() == true;
        return token.IsCancellationRequested ? new(false) : new(accepted, ignore.IsChecked == true, suppress.IsChecked == true);
    }
}
