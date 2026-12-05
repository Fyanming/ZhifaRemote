using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RemoteDesk.App.Media;
using RemoteDesk.App.Services;
using RemoteDesk.App.Themes;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Controls;

/// <summary>
/// 文件传输面板。
///
/// 两份状态：左边是「本机文件系统」（直接读写，不走网络），
/// 右边是「对端文件系统」（全部经 <see cref="FileTransferSession"/>）。
/// 这样设计的好处是上传下载只有一个方向，不会出现「两边都能拖」带来的语义歧义。
/// </summary>
public partial class FilePanel : UserControl
{
    private readonly ObservableCollection<FileEntry> _local = new();
    private readonly ObservableCollection<FileEntry> _remote = new();
    private readonly ObservableCollection<TransferItem> _queue = new();

    private FileTransferSession? _transfer;
    private string _localPath = FileTransferSession.LocalRoot;
    private string _remotePath = "";

    private CancellationTokenSource? _transferCts;

    public FilePanel()
    {
        InitializeComponent();

        LocalList.ItemsSource = _local;
        RemoteList.ItemsSource = _remote;
        QueueList.ItemsSource = _queue;

        // 键盘删除：选中后按 Delete。没有这个，用户会以为「只能看不能管」
        LocalList.PreviewKeyDown += OnLocalKeyDown;
        RemoteList.PreviewKeyDown += OnRemoteKeyDown;

        Loaded += (_, _) => { if (_local.Count == 0) LoadLocal(_localPath); };
    }

    /// <summary>会话建立后调用。</summary>
    public void Attach(RemoteSession session, bool isHost)
    {
        _transfer = new FileTransferSession(session, isHost);

        // 被控端自己就是主机，右栏直接读本地目录树即可（不需要绕回网络）
        _remotePath = "";
        if (isHost) LoadRemoteFromDisk("");
        else _ = LoadRemoteAsync("");
    }

    public void Detach()
    {
        try { _transferCts?.Cancel(); } catch (ObjectDisposedException) { }
        _transfer?.Dispose();
        _transfer = null;
    }

    // ===================== 左栏：本机 =====================

    private void LoadLocal(string path)
    {
        _local.Clear();
        try
        {
            var dir = new DirectoryInfo(path);
            if (!dir.Exists) { path = FileTransferSession.LocalRoot; dir = new DirectoryInfo(path); }

            _localPath = dir.FullName;
            LocalCrumb.Text = Pretty(dir.FullName, FileTransferSession.LocalRoot);
            LocalPathText.Text = dir.FullName;

            foreach (var d in dir.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if ((d.Attributes & FileAttributes.System) != 0) continue;
                _local.Add(FileEntry.Directory(d.Name, d.FullName));
            }

            foreach (var f in dir.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if ((f.Attributes & FileAttributes.System) != 0) continue;
                _local.Add(FileEntry.File(f.Name, f.FullName, f.Length,
                    new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("读取本机目录失败：" + path, ex);
        }
    }

    private void OnLocalUpClick(object sender, RoutedEventArgs e)
    {
        var parent = Directory.GetParent(_localPath);
        if (parent is not null) LoadLocal(parent.FullName);
    }

    private void OnLocalDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not FileEntry entry) return;
        if (!entry.IsDirectory) return;
        LoadLocal(entry.FullPath);
        e.Handled = true;
    }

    private void OnLocalKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Delete) return;
        DeleteLocalSelection();
        e.Handled = true;
    }

    private void DeleteLocalSelection()
    {
        var items = LocalList.SelectedItems.Cast<FileEntry>().ToList();
        if (items.Count == 0) return;

        // 回收站而不是永久删除：远控面板里误删的代价太高，而回收站是可撤销的
        var ok = 0;
        foreach (var it in items)
        {
            try
            {
                if (it.IsDirectory) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(it.FullPath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(it.FullPath,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                ok++;
            }
            catch (Exception ex) { AppLog.Warn("删除失败：" + it.FullPath, ex); }
        }

        if (ok > 0) LoadLocal(_localPath);
    }

    // ===================== 右栏：远程 =====================

    /// <summary>被控端：本机就是「远程」，直接读盘。</summary>
    private void LoadRemoteFromDisk(string relative)
    {
        _remote.Clear();
        try
        {
            var full = FileTransferSession.ResolveHost(relative);
            _remotePath = relative;
            RemoteCrumb.Text = string.IsNullOrEmpty(relative) ? FileTransferSession.HostRoot : relative;
            RemotePathText.Text = FileTransferSession.HostRoot;

            foreach (var d in Directory.EnumerateDirectories(full))
                _remote.Add(FileEntry.Directory(Path.GetFileName(d), d));

            foreach (var f in Directory.EnumerateFiles(full))
            {
                var info = new FileInfo(f);
                _remote.Add(FileEntry.File(info.Name, f, info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("读取远程目录失败：" + relative, ex);
        }
    }

    /// <summary>控制端：经协议列目录。骨架屏在请求期间显示。</summary>
    private async Task LoadRemoteAsync(string relative)
    {
        if (_transfer is null) return;

        RemoteSkeleton.Visibility = Visibility.Visible;
        StartSkeleton();

        try
        {
            var entries = await _transfer.ListAsync(relative).ConfigureAwait(true);
            _remote.Clear();
            _remotePath = relative;
            RemoteCrumb.Text = string.IsNullOrEmpty(relative) ? "主目录" : relative;
            RemotePathText.Text = "主目录";

            foreach (var e in entries)
            {
                _remote.Add(e.Kind == FileProtocol.EntryKind.Directory
                    ? FileEntry.Directory(e.Name, JoinRemote(relative, e.Name))
                    : FileEntry.File(e.Name, JoinRemote(relative, e.Name), e.Size, e.ModifiedMs));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("列远程目录失败", ex);
            ShowQueueError("列目录失败：" + ex.Message);
        }
        finally
        {
            RemoteSkeleton.Visibility = Visibility.Collapsed;
            StopSkeleton();
        }
    }

    private void StartSkeleton()
    {
        foreach (var child in RemoteSkeleton.Children.OfType<Border>())
            Motion.StartSkeleton(child);
    }

    private void StopSkeleton()
    {
        foreach (var child in RemoteSkeleton.Children.OfType<Border>())
            Motion.StopSkeleton(child);
    }

    private void OnRemoteUpClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_remotePath)) return;
        var idx = _remotePath.LastIndexOf('/');
        var parent = idx > 0 ? _remotePath[..idx] : "";
        _ = RefreshRemote(parent);
    }

    private void OnRemoteRefreshClick(object sender, RoutedEventArgs e) => _ = RefreshRemote(_remotePath);

    private Task RefreshRemote(string path)
    {
        if (_transfer is null) return Task.CompletedTask;
        return LoadRemoteAsync(path);
    }

    private void OnRemoteDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not FileEntry entry) return;
        if (!entry.IsDirectory) return;
        _ = RefreshRemote(entry.RelativePath);
        e.Handled = true;
    }

    private void OnRemoteKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Delete) return;
        _ = DeleteRemoteSelectionAsync();
        e.Handled = true;
    }

    private async Task DeleteRemoteSelectionAsync()
    {
        if (_transfer is null) return;
        var items = RemoteList.SelectedItems.Cast<FileEntry>().ToList();
        if (items.Count == 0) return;

        foreach (var it in items)
        {
            try { await _transfer.DeleteAsync(it.RelativePath).ConfigureAwait(true); }
            catch (Exception ex) { ShowQueueError("删除失败：" + it.Name + "：" + ex.Message); }
        }

        await RefreshRemote(_remotePath).ConfigureAwait(true);
    }

    // ===================== 传输 =====================

    private void OnSendClick(object sender, RoutedEventArgs e)
    {
        var picked = LocalList.SelectedItems.Cast<FileEntry>().Where(f => !f.IsDirectory).ToList();
        if (picked.Count == 0)
        {
            // 用文件选择框兜底：用户可能没选中任何东西，但也确实想发个文件
            var dlg = new OpenFileDialog { Multiselect = true, Title = "选择要发送的文件" };
            if (dlg.ShowDialog() != true) return;
            picked = dlg.FileNames.Select(p => FileEntry.File(Path.GetFileName(p), p, new FileInfo(p).Length, 0)).ToList();
        }

        _ = RunUploadAsync(picked);
    }

    private async Task RunUploadAsync(List<FileEntry> files)
    {
        if (_transfer is null) return;

        _transferCts?.Dispose();
        _transferCts = new CancellationTokenSource();
        var ct = _transferCts.Token;

        foreach (var f in files)
        {
            var rel = JoinRemote(_remotePath, f.Name);
            var item = new TransferItem(f.Name, TransferDirection.Upload);
            _queue.Insert(0, item);

            try
            {
                await _transfer.UploadAsync(f.FullPath, rel,
                    (done, total) => item.Update(done, total), ct).ConfigureAwait(true);

                item.Complete();
                // 成功不弹 toast：只做 1 → 1.03 → 1 的脉冲，用户视线不用离开
                Motion.Pulse(item.GlyphHost);
            }
            catch (OperationCanceledException)
            {
                item.Cancel();
            }
            catch (Exception ex)
            {
                item.Fail(ex.Message);
            }
        }

        await RefreshRemote(_remotePath).ConfigureAwait(true);
    }

    private void OnPullClick(object sender, RoutedEventArgs e)
    {
        var picked = RemoteList.SelectedItems.Cast<FileEntry>().Where(f => !f.IsDirectory).ToList();
        if (picked.Count == 0) return;
        _ = RunDownloadAsync(picked);
    }

    private async Task RunDownloadAsync(List<FileEntry> files)
    {
        if (_transfer is null) return;

        _transferCts?.Dispose();
        _transferCts = new CancellationTokenSource();
        var ct = _transferCts.Token;

        var lastLocal = string.Empty;

        foreach (var f in files)
        {
            var item = new TransferItem(f.Name, TransferDirection.Download);
            _queue.Insert(0, item);

            try
            {
                lastLocal = await _transfer.DownloadAsync(f.RelativePath,
                    (done, total) => item.Update(done, total), ct).ConfigureAwait(true);

                item.Complete();
                Motion.Pulse(item.GlyphHost);
            }
            catch (OperationCanceledException)
            {
                item.Cancel();
            }
            catch (Exception ex)
            {
                item.Fail(ex.Message);
            }
        }

        // 下载完成后把左栏切到下载目录：用户的下一步几乎总是「去打开它」
        if (!string.IsNullOrEmpty(lastLocal))
        {
            var dir = Path.GetDirectoryName(lastLocal);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) LoadLocal(dir);
        }
    }

    private void OnQueueCancelClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TransferItem item) return;

        // 排队中：直接从队列移除。进行中：取消整个 CTS（一次只跑一个任务）
        if (item.State is TransferState.Queued)
        {
            _queue.Remove(item);
            return;
        }

        try { _transferCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void OnClearDoneClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _queue.Where(i => i.State is TransferState.Done or TransferState.Failed
                                                  or TransferState.Canceled).ToList())
        {
            _queue.Remove(item);
        }
    }

    private void ShowQueueError(string message)
    {
        var item = new TransferItem("操作失败", TransferDirection.Download);
        item.Fail(message);
        _queue.Insert(0, item);
    }

    // ===================== 工具 =====================

    private static string JoinRemote(string dir, string name)
        => string.IsNullOrEmpty(dir) ? name : dir + "/" + name;

    private static string Pretty(string full, string root)
    {
        var rel = FileTransferSession.ToRelative(full, root);
        return rel == full ? full : "本机 / " + rel.Replace('\\', '/');
    }

    /// <summary>
    /// 列表项。用同一个类型表示本机与远程两栏：字段含义靠 <see cref="FullPath"/>
    /// 与 <see cref="RelativePath"/> 区分，避免为两边各写一个几乎相同的类。
    /// </summary>
    public sealed class FileEntry
    {
        public required string Name { get; init; }
        public required bool IsDirectory { get; init; }
        public string FullPath { get; init; } = "";
        public string RelativePath { get; init; } = "";
        public long Size { get; init; }
        public long ModifiedMs { get; init; }

        public string Glyph => IsDirectory ? Icons.Folder : Icons.Log;

        /// <summary>
        /// 图标颜色。用 DynamicResource 的键名而不是 Brush 实例：
        /// 主题切换时 Brush 实例会被整体替换，绑死实例的话切到浅色主题后
        /// 目录图标还是深色主题那一支的颜色。
        /// </summary>
        public string GlyphKey => IsDirectory ? "Accent" : "TextTertiary";

        public string SizeText => IsDirectory ? "" : Format(Size);

        public static FileEntry Directory(string name, string full) => new()
        {
            Name = name, IsDirectory = true, FullPath = full, RelativePath = full,
        };

        public static FileEntry File(string name, string full, long size, long mtime) => new()
        {
            Name = name, IsDirectory = false, FullPath = full, RelativePath = full,
            Size = size, ModifiedMs = mtime,
        };

        public static string Format(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
            return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        }
    }

    public enum TransferDirection { Upload, Download }

    public enum TransferState { Queued, Running, Done, Failed, Canceled }

    /// <summary>
    /// 队列项。状态用「图标 + 颜色 + 文字」三重编码：
    /// 只有颜色时，色弱用户分不出成功与失败；只有图标时，扫视一眼认不出这是成功还是取消。
    ///
    /// 继承 <see cref="Border"/> 而不是裸的 INotifyPropertyChanged：
    /// 成功时的 1 → 1.03 → 1 脉冲需要一个真实的可视元素作为落点，
    /// 而数据模板里的元素不好从外面拿到，所以每个队列项自带一个不可见的锚点。
    /// 多占几十字节，换掉「找元素」的整段胶水代码。
    /// </summary>
    public sealed class TransferItem : Border, INotifyPropertyChanged
    {
        private TransferState _state = TransferState.Running;
        private long _done;
        private long _total;
        private string _reason = "";

        public TransferItem(string name, TransferDirection direction)
        {
            FileName = name;
            Direction = direction;
            Detail = direction == TransferDirection.Upload ? "正在发送…" : "正在接收…";
            // 锚点不可见也不可点，只给动画用
            Visibility = Visibility.Collapsed;
            IsHitTestVisible = false;
            Width = Height = 1;
        }

        /// <summary>
        /// 文件名。刻意不叫 Name：TransferItem 继承自 Border，
        /// 而 FrameworkElement.Name 是「x:Name 里的元素标识」，重名会让 XAML 绑定
        /// 与 ElementName 解析悄悄取错对象。
        /// </summary>
        public string FileName { get; }

        public TransferDirection Direction { get; }

        /// <summary>给脉冲动效用的锚点：就是这一项自己。</summary>
        public FrameworkElement GlyphHost => this;

        public TransferState State
        {
            get => _state;
            private set
            {
                _state = value;
                Raise(nameof(Glyph), nameof(Detail), nameof(Percent),
                    nameof(PercentValue), nameof(BarVisibility), nameof(CancelVisibility));
            }
        }

        public string Detail { get; private set; }

        public string Percent => _total <= 0 ? "" : (int)Math.Clamp(_done * 100 / _total, 0, 100) + "%";

        public double PercentValue => _total <= 0 ? 0 : Math.Clamp(_done * 100.0 / _total, 0, 100);

        public string Glyph => _state switch
        {
            TransferState.Done => Icons.Success,
            TransferState.Failed => Icons.Failed,
            TransferState.Canceled => Icons.Cancel,
            TransferState.Queued => Icons.Waiting,
            _ => Direction == TransferDirection.Upload ? Icons.Upload : Icons.Download,
        };

        public Brush GlyphBrush
        {
            get
            {
                var key = _state switch
                {
                    TransferState.Done => "Success",
                    TransferState.Failed => "Danger",
                    TransferState.Canceled => "TextTertiary",
                    TransferState.Queued => "TextTertiary",
                    _ => "Accent",
                };
                return (Brush)Application.Current.Resources[key];
            }
        }

        public Visibility BarVisibility => _state == TransferState.Running ? Visibility.Visible : Visibility.Collapsed;

        public Visibility CancelVisibility =>
            _state is TransferState.Running or TransferState.Queued ? Visibility.Visible : Visibility.Collapsed;

        public void Update(long done, long total)
        {
            _done = done;
            _total = total;
            Detail = $"{FileEntry.Format(done)} / {FileEntry.Format(total)}";
            Raise(nameof(Detail), nameof(Percent), nameof(PercentValue));
        }

        public void Complete()
        {
            Detail = "已完成 · " + FileEntry.Format(_total);
            State = TransferState.Done;
        }

        public void Fail(string reason)
        {
            _reason = reason;
            // 失败原因就地显示，不弹 toast —— 用户视线不用离开出错的那一行
            Detail = "失败 · " + reason;
            State = TransferState.Failed;
        }

        public void Cancel()
        {
            Detail = "已取消" + (_total > 0 ? $" · {FileEntry.Format(_done)} / {FileEntry.Format(_total)}" : "");
            State = TransferState.Canceled;
        }

        public string Reason => _reason;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Raise(params string[] names)
        {
            foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
        }
    }
}
