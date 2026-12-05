using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RemoteDesk.App.Services;

namespace RemoteDesk.App.Views;

/// <summary>
/// 控制端的端口映射面板（v1.2.46）。
///
/// 只负责「编辑规则 + 启动/停止监听」；真正的转发在 <see cref="PortForwardClient"/>，
/// 生命周期跟随会话窗口——关掉这个窗口不会停掉正在跑的映射，避免用户误以为还在转发
/// 但其实已经断了。
/// </summary>
public partial class PortForwardWindow : Window
{
    private readonly PortForwardClient _client;
    private readonly ObservableCollection<RuleRow> _rows = new();

    public PortForwardWindow(PortForwardClient client, string hostName)
    {
        _client = client;
        InitializeComponent();

        SubtitleText.Text = $"把 {hostName} 本机的端口，映射到这台电脑的本地端口。流量经加密会话转发。";
        RulesList.ItemsSource = _rows;

        _client.StatusChanged += OnClientStatus;
        RulesList.SelectionChanged += (_, _) => UpdateButtons();
        Closed += (_, _) => _client.StatusChanged -= OnClientStatus;

        Reload();
    }

    private void Reload()
    {
        var rules = Settings.Current.PortForwardRules;
        _rows.Clear();
        foreach (var rule in rules) _rows.Add(new RuleRow(rule, _client.IsRunning(rule.LocalPort)));
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private RuleRow? Selected => RulesList.SelectedItem as RuleRow;

    private void UpdateButtons()
    {
        var row = Selected;
        var running = row is not null && _client.IsRunning(row.Rule.LocalPort);
        StartButton.IsEnabled = row is not null && !running;
        StopButton.IsEnabled = running;
        DeleteButton.IsEnabled = row is not null;
    }

    private void OnClientStatus(string status) => Dispatcher.InvokeAsync(() =>
    {
        StatusText.Text = status;
        Reload();
    });

    private void OnPortPreviewInput(object sender, TextCompositionEventArgs e)
        => e.Handled = e.Text.Any(c => !char.IsDigit(c));

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        if (!TryParsePort(LocalPortBox.Text, out var local) || !TryParsePort(RemotePortBox.Text, out var remote))
        {
            StatusText.Text = "请填写 1–65535 之间的端口号";
            return;
        }

        var settings = Settings.Current;
        if (settings.PortForwardRules.Any(r => r.LocalPort == local))
        {
            StatusText.Text = $"本机端口 {local} 已经有映射规则";
            return;
        }

        var rule = new PortForwardRule
        {
            LocalPort = local,
            RemotePort = remote,
            LanAccess = LanAccessBox.IsChecked == true,
            Enabled = true,
        };

        if (!_client.Start(rule, out var error))
        {
            StatusText.Text = error ?? "启动失败";
            return;
        }

        settings.PortForwardRules.Add(rule);
        settings.Save();

        LocalPortBox.Text = "";
        RemotePortBox.Text = "";
        StatusText.Text = $"已添加 {local} → 远端 {remote}";
        Reload();
        RulesList.SelectedIndex = _rows.Count - 1;
    }

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        var row = Selected;
        if (row is null) return;
        if (_client.Start(row.Rule, out var error))
        {
            row.Rule.Enabled = true;
            Settings.Current.Save();
            StatusText.Text = $"已启动 {row.Rule.LocalPort} → 远端 {row.Rule.RemotePort}";
            Reload();
        }
        else
        {
            StatusText.Text = error ?? "启动失败";
        }
    }

    private void OnStopClick(object sender, RoutedEventArgs e)
    {
        var row = Selected;
        if (row is null) return;
        _client.Stop(row.Rule.LocalPort);
        StatusText.Text = $"已停止本机 {row.Rule.LocalPort}";
        Reload();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        var row = Selected;
        if (row is null) return;
        _client.Stop(row.Rule.LocalPort);

        Settings.Current.PortForwardRules.RemoveAll(r =>
            r.LocalPort == row.Rule.LocalPort && r.RemotePort == row.Rule.RemotePort);
        Settings.Current.Save();
        StatusText.Text = "已删除规则";
        Reload();
    }

    private static bool TryParsePort(string text, out int port)
        => int.TryParse(text?.Trim(), out port) && port is >= 1 and <= 65535;

    /// <summary>列表行。状态根据当前监听集合动态计算，不缓存过期状态。</summary>
    private sealed class RuleRow
    {
        private static readonly Brush RunningFill = Frozen(Color.FromArgb(0x26, 0x34, 0xC7, 0x59));
        private static readonly Brush RunningInk = Frozen(Color.FromRgb(0x1E, 0x8E, 0x3E));
        private static readonly Brush StoppedFill = Frozen(Color.FromArgb(0x18, 0x80, 0x80, 0x80));
        private static readonly Brush StoppedInk = Frozen(Color.FromRgb(0x77, 0x77, 0x77));

        public PortForwardRule Rule { get; }
        public bool Running { get; }
        public string Title { get; }
        public string Detail { get; }
        public string StatusText { get; }
        public Brush StatusFill { get; }
        public Brush StatusInk { get; }

        public RuleRow(PortForwardRule rule, bool running)
        {
            Rule = rule;
            Running = running;
            Title = $"本机 {(rule.LanAccess ? "0.0.0.0" : "127.0.0.1")}:{rule.LocalPort}  →  远端 {rule.RemotePort}";
            Detail = running ? "正在转发" : "已停止";
            StatusText = running ? "运行中" : "已停止";
            StatusFill = running ? RunningFill : StoppedFill;
            StatusInk = running ? RunningInk : StoppedInk;
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}

