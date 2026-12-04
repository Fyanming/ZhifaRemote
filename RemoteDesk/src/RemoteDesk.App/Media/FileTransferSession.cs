using System.IO;
using System.Security.Cryptography;
using System.Text;
using RemoteDesk.App.Services;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Media;

/// <summary>
/// 文件传输会话。两端各持一份：同一套协议代码，靠 <c>_isHost</c> 决定「响应请求」还是「发起请求」。
///
/// 为什么不写两份实现：文件传输最容易出的 bug 是「上传能过、下载不能过」这类单侧问题。
/// 收发共用同一份 <see cref="FileProtocol"/> 加上对称的会话类，能保证两侧的
/// 分块大小、偏移计算、错误语义完全一致。
///
/// 并发策略：一次只跑一个传输任务。文件传输是用户可见的长任务，
/// 并行多个只会让进度条互相抢带宽、让「还剩多久」彻底失去意义。
/// 真要排队，应该在 UI 层排队，而不是在这里开多个并发流。
/// </summary>
public sealed class FileTransferSession : IDisposable
{
    /// <summary>被控端允许访问的根目录。任何拼出来的路径都必须落在它下面。</summary>
    public static string HostRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "RemoteDesk");

    /// <summary>控制端下载文件的落盘目录（用户「下载」文件夹下的子目录）。</summary>
    public static string DownloadDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "RemoteDesk");

    /// <summary>控制端本地可上传的起点目录。</summary>
    public static string LocalRoot { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly RemoteSession _session;
    private readonly bool _isHost;
    private readonly ushort _streamId;

    // ---- 控制端（发起方）状态 ----
    private TaskCompletionSource<byte[]>? _pending;
    private TaskCompletionSource<bool>? _ready;
    private TaskCompletionSource<bool>? _done;
    private FileStream? _sink;
    private long _expectedSize;

    // ---- 被控端（响应方）状态 ----
    private FileStream? _source;
    private string? _putPath;
    private long _putSize;
    private long _putReceived;

    private long _received;
    private bool _disposed;

    public const ushort DefaultStreamId = 2;

    public FileTransferSession(RemoteSession session, bool isHost, ushort streamId = DefaultStreamId)
    {
        _session = session;
        _isHost = isHost;
        _streamId = streamId;
        _session.FileReceived += OnFileReceived;

        if (isHost)
        {
            // 被控端要有一个可浏览的根目录，否则首次连接时列表是空的，
            // 用户会以为「文件功能坏了」。建目录是幂等的。
            try { Directory.CreateDirectory(HostRoot); }
            catch (Exception ex) { AppLog.Warn("创建接收目录失败：" + HostRoot, ex); }
        }
    }

    /// <summary>
    /// 已收/已发的字节数。UI 用它算进度。
    /// 这个字段会被收发两条线程同时写（发送循环在后台线程、接收在 UI 线程），
    /// 所以统一走 Interlocked 读写 —— 32 位进程上读撕裂的 long 会拿到一个荒唐的大数。
    /// </summary>
    public long Transferred => Interlocked.Read(ref _received);

    /// <summary>本次传输的总字节数（0 表示还没拿到对端的文件信息）。</summary>
    public long Total { get; private set; }

    // ===================== 收 =====================

    private void OnFileReceived(ushort streamId, byte[] payload)
    {
        if (streamId != _streamId || payload.Length == 0) return;

        // 直接在收帧线程上处理，不切 UI 线程。
        //
        // 原因：控制端的 ListAsync/DownloadAsync 会 await 一个由这里完成的 TaskCompletionSource。
        // 如果把处理体丢进 Dispatcher.InvokeAsync，而调用方正跑在 UI 线程上并等待这个 TCS，
        // 就会形成「UI 线程等 TCS ← TCS 等 UI 线程」的死锁 —— 第一次列目录就会卡住整个窗口。
        // 处理体本身不碰任何 UI 对象（只动文件流与 TCS），所以在收帧线程上跑是安全的。
        if (_disposed) return;
        if (_isHost) HandleAsHost(payload);
        else HandleAsGuest(payload);
    }

    // ---------------- 被控端：响应请求 ----------------

    private void HandleAsHost(byte[] payload)
    {
        switch (payload[0])
        {
            case FileProtocol.List:
                _ = ReplyListAsync(FileProtocol.ParseText(payload) ?? "");
                break;

            case FileProtocol.Get:
                _ = ServeFileAsync(FileProtocol.ParseText(payload) ?? "");
                break;

            case FileProtocol.Put:
                BeginPut(payload);
                break;

            case FileProtocol.Chunk:
                ContinuePut(payload);
                break;

            case FileProtocol.MkDir:
                ReplyOk(TryMkDir(FileProtocol.ParseText(payload) ?? ""));
                break;

            case FileProtocol.Delete:
                ReplyOk(TryDelete(FileProtocol.ParseText(payload) ?? ""));
                break;
        }
    }

    private async Task ReplyListAsync(string path)
    {
        try
        {
            var dir = ResolveHost(path);
            var list = new List<FileProtocol.Entry>();

            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var info = new DirectoryInfo(d);
                list.Add(new FileProtocol.Entry(FileProtocol.EntryKind.Directory, info.Name, 0,
                    new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }

            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var info = new FileInfo(f);
                list.Add(new FileProtocol.Entry(FileProtocol.EntryKind.File, info.Name, info.Length,
                    new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
            }

            await SendAsync(FileProtocol.BuildListResult(list)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendAsync(FileProtocol.BuildError(Friendly(ex))).ConfigureAwait(false);
        }
    }

    private async Task ServeFileAsync(string path)
    {
        try
        {
            var full = ResolveHost(path);
            if (!File.Exists(full)) throw new FileNotFoundException("文件不存在");

            _source?.Dispose();
            _source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            Total = _source.Length;
            await SendAsync(FileProtocol.BuildMeta(_source.Length)).ConfigureAwait(false);

            var buf = new byte[FileProtocol.ChunkSize];
            long offset = 0;
            int read;

            // 逐块 await 发送而不是「一股脑塞进发送队列」：
            // 队列积压会让内存涨到文件大小，而且弱网下用户按取消要等队列排空才停得下来
            while ((read = await _source.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                await SendAsync(FileProtocol.BuildChunk(offset, buf.AsSpan(0, read))).ConfigureAwait(false);
                offset += read;
                Interlocked.Exchange(ref _received, offset);
            }

            await SendAsync(FileProtocol.BuildDone()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await SendAsync(FileProtocol.BuildError(Friendly(ex))).ConfigureAwait(false);
        }
        finally
        {
            _source?.Dispose();
            _source = null;
        }
    }

    private void BeginPut(byte[] payload)
    {
        try
        {
            // 布局：0x04 | utf8 path | i64 size —— 路径长度不固定，只能从尾部倒着读大小
            if (payload.Length < 10) throw new InvalidDataException("上传请求格式错误");
            var size = BitConverter.ToInt64(payload, payload.Length - 8);
            var path = Encoding.UTF8.GetString(payload, 1, payload.Length - 9);

            var full = ResolveHost(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);

            _sink?.Dispose();
            _sink = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous);
            _putPath = full;
            _putSize = size;
            _putReceived = 0;
            Total = size;
            Interlocked.Exchange(ref _received, 0);

            _ = SendAsync(FileProtocol.BuildReady());
        }
        catch (Exception ex)
        {
            _sink?.Dispose();
            _sink = null;
            _ = SendAsync(FileProtocol.BuildError(Friendly(ex)));
        }
    }

    private void ContinuePut(byte[] payload)
    {
        if (_sink is null || !FileProtocol.TryParseChunk(payload, out _, out var data)) return;

        try
        {
            _sink.Write(data, 0, data.Length);
            _putReceived += data.Length;
            Interlocked.Exchange(ref _received, _putReceived);

            if (_putReceived < _putSize) return;

            _sink.Flush();
            _sink.Dispose();
            _sink = null;
            _ = SendAsync(FileProtocol.BuildOk(true));
            AppLog.Info($"文件接收完成：{_putPath}（{_putSize} 字节）");
        }
        catch (Exception ex)
        {
            try { _sink?.Dispose(); } catch { }
            _sink = null;
            _ = SendAsync(FileProtocol.BuildError(Friendly(ex)));
        }
    }

    private void ReplyOk(bool ok) => _ = SendAsync(FileProtocol.BuildOk(ok));

    private bool TryMkDir(string path)
    {
        try { Directory.CreateDirectory(ResolveHost(path)); return true; }
        catch (Exception ex) { AppLog.Warn("新建文件夹失败", ex); return false; }
    }

    private bool TryDelete(string path)
    {
        try
        {
            var full = ResolveHost(path);
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
            else if (File.Exists(full)) File.Delete(full);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("删除失败", ex);
            return false;
        }
    }

    // ---------------- 控制端：发起请求 ----------------

    private void HandleAsGuest(byte[] payload)
    {
        switch (payload[0])
        {
            case FileProtocol.ListResult:
                if (FileProtocol.TryParseListResult(payload, out _)) _pending?.TrySetResult(payload);
                else _pending?.TrySetException(new InvalidDataException("目录列表解析失败"));
                break;

            case FileProtocol.Meta:
            {
                if (!FileProtocol.TryParseMeta(payload, out var size, out _)) return;
                _expectedSize = size;
                Total = size;
                Interlocked.Exchange(ref _received, 0);
                _pending?.TrySetResult(payload);
                break;
            }

            case FileProtocol.Chunk:
            {
                if (!FileProtocol.TryParseChunk(payload, out var offset, out var data)) return;
                try
                {
                    // 用偏移做定位而不是顺序写：万一中间丢了一块，顺序写会把后面全错位，
                    // 而按偏移写至少能让「坏在哪一段」在文件内容上可定位
                    _sink?.Seek(offset, SeekOrigin.Begin);
                    _sink?.Write(data, 0, data.Length);
                    Interlocked.Exchange(ref _received, offset + data.Length);
                }
                catch (IOException ex) { AppLog.Warn("写入下载文件失败", ex); }
                break;
            }

            case FileProtocol.Done:
                // 长度对不上说明中间丢了块：DAG 已到但文件是残的。
                // 这种「大小对了内容坏了」的问题比直接失败更难发现，所以必须报错。
                if (_sink is not null && _expectedSize > 0 && _sink.Length < _expectedSize)
                    _done?.TrySetException(new IOException(
                        $"传输不完整：收到 {_sink.Length} / {_expectedSize} 字节"));
                else
                    _done?.TrySetResult(true);
                break;

            case FileProtocol.Ready:
                _ready?.TrySetResult(true);
                break;

            case FileProtocol.Ok:
                _pending?.TrySetResult(payload);
                break;

            case FileProtocol.Error:
            {
                var reason = new IOException(FileProtocol.ParseText(payload) ?? "对端返回错误");
                _pending?.TrySetException(reason);
                _ready?.TrySetException(reason);
                _done?.TrySetException(reason);
                break;
            }
        }
    }

    /// <summary>控制端发起 List 时清空上一次的超时残留（超时那次块可能晚到）。</summary>
    private void ResetGuestDownloadState()
    {
        _pending = null;
        _done = null;
        _expectedSize = 0;
        Total = 0;
        Interlocked.Exchange(ref _received, 0);
    }

    /// <summary>列目录。返回的条目已按「目录优先 + 名称」排好。</summary>
    public async Task<List<FileProtocol.Entry>> ListAsync(string path, CancellationToken ct = default)
    {
        ResetGuestDownloadState();
        var reply = await RequestAsync(FileProtocol.BuildList(path), ct).ConfigureAwait(false);
        return FileProtocol.TryParseListResult(reply, out var entries) ? entries : new List<FileProtocol.Entry>();
    }

    /// <summary>
    /// 下载一个文件到本机 <see cref="DownloadDir"/>。
    /// <paramref name="progress"/> 收到 (已收字节, 总字节)，固定 120ms 回调一次 ——
    /// 每块都回调会让 UI 线程被进度刷新淹没，反而拖慢传输本身。
    /// </summary>
    public async Task<string> DownloadAsync(string remotePath, Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(DownloadDir);
        var name = Path.GetFileName(remotePath);
        var local = UniquePath(Path.Combine(DownloadDir, name));

        ResetGuestDownloadState();
        _pending = NewTcs<byte[]>();

        await SendAsync(FileProtocol.BuildGet(remotePath)).ConfigureAwait(false);

        // 先等 Meta（含文件大小），再开文件流；
        // 提前开会先创建一个 0 字节文件，失败时留下个空壳让用户困惑
        var meta = await _pending.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        if (!FileProtocol.TryParseMeta(meta, out var size, out _)) throw new InvalidDataException("对端未返回文件信息");

        _done = NewTcs<bool>();
        _sink = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024,
            FileOptions.Asynchronous);

        using var ticker = new Timer(_ => progress?.Invoke(Transferred, size), null, 0, 120);
        try
        {
            await _done.Task.WaitAsync(TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
        }
        finally
        {
            ticker.Dispose();
            _sink?.Dispose();
            _sink = null;
            _pending = null;
            _done = null;
        }

        progress?.Invoke(size, size);
        return local;
    }

    /// <summary>
    /// 上传本地文件到对端的 <paramref name="remotePath"/>（相对被控端根目录）。
    /// </summary>
    public async Task UploadAsync(string localPath, string remotePath, Action<long, long>? progress = null,
        CancellationToken ct = default)
    {
        var info = new FileInfo(localPath);
        if (!info.Exists) throw new FileNotFoundException("本地文件不存在", localPath);

        ResetGuestDownloadState();
        _ready = NewTcs<bool>();

        Total = info.Length;
        Interlocked.Exchange(ref _received, 0);

        await SendAsync(FileProtocol.BuildPut(remotePath, info.Length)).ConfigureAwait(false);
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

        await using var src = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buf = new byte[FileProtocol.ChunkSize];
        long offset = 0;
        int read;

        _pending = NewTcs<byte[]>();
        using var ticker = new Timer(_ => progress?.Invoke(Transferred, info.Length), null, 0, 120);

        while ((read = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            await SendAsync(FileProtocol.BuildChunk(offset, buf.AsSpan(0, read))).ConfigureAwait(false);
            offset += read;
            Interlocked.Exchange(ref _received, offset);
        }

        // 被控端收满 size 才回 Ok，所以这里必须等到 Ok 才能说「上传成功」——
        // 否则会在对方磁盘写失败时误报成功
        await _pending.Task.WaitAsync(TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
        progress?.Invoke(info.Length, info.Length);

        _ready = null;
        _pending = null;
    }

    public async Task<bool> MakeDirectoryAsync(string path, CancellationToken ct = default)
    {
        ResetGuestDownloadState();
        var reply = await RequestAsync(FileProtocol.BuildMkDir(path), ct).ConfigureAwait(false);
        return reply.Length >= 2 && reply[0] == FileProtocol.Ok && reply[1] == 1;
    }

    public async Task<bool> DeleteAsync(string path, CancellationToken ct = default)
    {
        ResetGuestDownloadState();
        var reply = await RequestAsync(FileProtocol.BuildDelete(path), ct).ConfigureAwait(false);
        return reply.Length >= 2 && reply[0] == FileProtocol.Ok && reply[1] == 1;
    }

    /// <summary>发一个「一问一答」请求。带超时：对端卡住时不能让 UI 永远转圈。</summary>
    private async Task<byte[]> RequestAsync(byte[] request, CancellationToken ct)
    {
        var tcs = NewTcs<byte[]>();
        _pending = tcs;
        try
        {
            await SendAsync(request).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        }
        finally
        {
            if (ReferenceEquals(_pending, tcs)) _pending = null;
        }
    }

    /// <summary>
    /// 发送串行化。这一点是必须的，不是优化：
    ///
    /// 协议的流语义依赖「块按偏移顺序到达」，而 <see cref="FileTransferSession"/>
    /// 里既有一个后台发送循环（读盘 → 发块），又有 UI 线程发起的控制帧（List/Get/Put）。
    /// 两边并发调 SendFileAsync 时，块与块之间会被插进一个控制帧，
    /// 对端的顺序写就会错位 —— 表现为「文件下下来是坏的，但大小对」。
    ///
    /// 这里用一个极简的串行队列：同一时刻只有一个在飞，其余排队。
    /// 不引 SemaphoreSlim 之外的锁，避免在 UI 线程上同步等待造成死锁。
    /// </summary>
    private readonly Queue<(byte[] Payload, TaskCompletionSource Done)> _outbound = new();
    private bool _pumping;

    private Task SendAsync(byte[] payload)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_outbound)
        {
            _outbound.Enqueue((payload, tcs));
            if (_pumping) return tcs.Task;
            _pumping = true;
        }

        _ = PumpOutboundAsync();
        return tcs.Task;
    }

    private async Task PumpOutboundAsync()
    {
        while (true)
        {
            (byte[] Payload, TaskCompletionSource Done) item;
            lock (_outbound)
            {
                if (_outbound.Count == 0)
                {
                    _pumping = false;
                    return;
                }
                item = _outbound.Dequeue();
            }

            try
            {
                await _session.SendFileAsync(_streamId, item.Payload).ConfigureAwait(false);
                item.Done.TrySetResult();
            }
            catch (Exception ex)
            {
                item.Done.TrySetException(ex);
            }
        }
    }

    private static TaskCompletionSource<T> NewTcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ===================== 路径安全 =====================

    /// <summary>
    /// 把对端传来的相对路径解析成绝对路径，并强制它落在 <see cref="HostRoot"/> 内。
    ///
    /// 这是整个文件功能唯一的安全边界：对端是「已授权的访客」，不是「本机管理员」。
    /// 不做这个检查，一个 <c>..\..\Windows\System32</c> 就能把系统目录暴露出去。
    /// 必须先 <see cref="Path.GetFullPath(string)"/> 归一化再比前缀，
    /// 才能挡住 <c>a/../../../..</c> 这类变形路径。
    /// </summary>
    public static string ResolveHost(string relative)
    {
        var root = Path.GetFullPath(HostRoot);
        var clean = (relative ?? "").Replace('/', Path.DirectorySeparatorChar)
                                    .TrimStart(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, clean));

        // 注意要比到分隔符：否则 C:\Users\x\RemoteDeskEvil 会被当成在 C:\Users\x\RemoteDesk 之内
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!string.Equals(full, root, StringComparison.OrdinalIgnoreCase) &&
            !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("路径越界");

        return full;
    }

    /// <summary>
    /// 本地路径 → 相对路径（用于上传时显示对端位置）。
    /// 只允许从 <see cref="LocalRoot"/> 之下取，越界返回文件名本身。
    /// </summary>
    public static string ToRelative(string localPath, string root)
    {
        try
        {
            var rel = Path.GetRelativePath(root, localPath);
            return rel.StartsWith("..") ? Path.GetFileName(localPath) : rel;
        }
        catch
        {
            return Path.GetFileName(localPath);
        }
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{name}-{RandomNumberGenerator.GetHexString(6)}{ext}");
    }

    private static string Friendly(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "无权访问该路径",
        FileNotFoundException => "文件不存在",
        DirectoryNotFoundException => "目录不存在",
        IOException io => "磁盘读写失败：" + io.Message,
        _ => ex.Message,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _session.FileReceived -= OnFileReceived;

        try { _source?.Dispose(); } catch { }
        try { _sink?.Dispose(); } catch { }
        _source = null;
        _sink = null;

        _pending?.TrySetCanceled();
        _ready?.TrySetCanceled();
        _done?.TrySetCanceled();

        lock (_outbound)
        {
            while (_outbound.Count > 0) _outbound.Dequeue().Done.TrySetCanceled();
            _pumping = false;
        }
    }
}
