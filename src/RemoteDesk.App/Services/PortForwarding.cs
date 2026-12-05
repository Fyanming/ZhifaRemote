using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Services;

/// <summary>
/// 被控端端口映射：把控制端转发过来的连接，连到本机 127.0.0.1:目标端口。
///
/// 安全边界（这些不是可选项）：
///   · 默认关闭，必须在设置里打开「端口映射」并配置目标端口白名单；
///   · 目标地址永远是 127.0.0.1，不能指定其它主机——否则本机就成了一台内网跳板；
///   · 每个 Open 都重新读一次设置：会话中途关掉开关，后续连接立刻被拒；
///   · 并发连接数有上限，防止被刷爆本机端口/句柄。
/// </summary>
public sealed class PortForwardHost : IDisposable
{
    private const int MaxConnections = 16;
    private const int ReadChunk = 16 * 1024;

    private readonly RemoteSession _session;
    private readonly ConcurrentDictionary<ushort, HostConn> _connections = new();
    private bool _disposed;

    /// <summary>活动连接数（HUD/诊断用）。</summary>
    public int ActiveConnections => _connections.Count;

    public PortForwardHost(RemoteSession session)
    {
        _session = session;
        _session.PortForwardReceived += OnMessage;
    }

    private void OnMessage(ushort streamId, PortForwardMessage message)
    {
        if (_disposed) return;
        switch (message.Op)
        {
            case PortForwardOp.Open:
                _ = OpenAsync(streamId, message.TargetPort);
                break;
            case PortForwardOp.Data:
                if (_connections.TryGetValue(streamId, out var conn))
                {
                    // 队列满说明本机写不出去（对端不读/磁盘忙）：宁可断开这条连接，
                    // 也绝不能丢字节——TCP 字节流丢一段就是静默数据损坏。
                    if (!conn.ToSocket.Writer.TryWrite(message.Data))
                        CloseConnection(streamId, notifyPeer: true);
                }
                break;
            case PortForwardOp.Close:
                CloseConnection(streamId, notifyPeer: false);
                break;
        }
    }

    private async Task OpenAsync(ushort streamId, ushort targetPort)
    {
        // 每次连接都重新读设置：会话中途关掉开关必须立即生效
        var s = Settings.Current;
        if (!s.AllowPortForward)
        {
            await FailAsync(streamId, PortForwardFailure.HostDisabled,
                "被控端未开启端口映射（设置 → 安全 → 端口映射）").ConfigureAwait(false);
            return;
        }

        if (targetPort == 0 || !s.AllowedForwardPorts.Contains(targetPort))
        {
            await FailAsync(streamId, PortForwardFailure.PortNotAllowed,
                $"被控端不允许映射端口 {targetPort}（请在被控端把它加入白名单）").ConfigureAwait(false);
            return;
        }

        if (_connections.Count >= MaxConnections)
        {
            await FailAsync(streamId, PortForwardFailure.TooMany,
                $"被控端并发映射连接已达上限（{MaxConnections}）").ConfigureAwait(false);
            return;
        }

        var client = new TcpClient { NoDelay = true };
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await client.ConnectAsync(IPAddress.Loopback, targetPort, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            client.Dispose();
            AppLog.Warn($"端口映射：连接本机 {targetPort} 失败：{ex.Message}");
            await FailAsync(streamId, PortForwardFailure.ConnectFailed,
                $"被控端本机端口 {targetPort} 无法连接（服务未启动或拒绝连接）").ConfigureAwait(false);
            return;
        }

        var conn = new HostConn(streamId, client);
        if (!_connections.TryAdd(streamId, conn))
        {
            conn.Dispose();
            return;
        }

        _ = Task.Run(() => WriteLoopAsync(conn));
        _ = Task.Run(() => ReadLoopAsync(conn));

        try
        {
            await _session.SendPortForwardAsync(streamId, PortForwardCodec.OpenOk()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Debug("端口映射 OpenOk 发送失败：" + ex.Message);
            CloseConnection(streamId, notifyPeer: false);
            return;
        }

        AppLog.Info($"端口映射：已连接本机 127.0.0.1:{targetPort}（stream {streamId}）");
    }

    private async Task FailAsync(ushort streamId, byte reason, string message)
    {
        try
        {
            await _session.SendPortForwardAsync(streamId, PortForwardCodec.OpenFail(reason, message)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Debug("端口映射 OpenFail 发送失败：" + ex.Message);
        }
        AppLog.Info($"端口映射被拒绝（stream {streamId}）：{message}");
    }

    private async Task ReadLoopAsync(HostConn conn)
    {
        var buffer = new byte[ReadChunk];
        try
        {
            var stream = conn.Client.GetStream();
            while (!conn.Closed)
            {
                var n = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (n <= 0) break;
                await _session.SendPortForwardAsync(
                    conn.StreamId, PortForwardCodec.Data(buffer.AsSpan(0, n))).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"端口映射读取结束（stream {conn.StreamId}）：{ex.Message}");
        }
        finally
        {
            CloseConnection(conn.StreamId, notifyPeer: true);
        }
    }

    private async Task WriteLoopAsync(HostConn conn)
    {
        try
        {
            var stream = conn.Client.GetStream();
            await foreach (var data in conn.ToSocket.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (conn.Closed) break;
                if (data.Length == 0) continue;
                await stream.WriteAsync(data).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"端口映射写入结束（stream {conn.StreamId}）：{ex.Message}");
        }
        finally
        {
            CloseConnection(conn.StreamId, notifyPeer: true);
        }
    }

    private void CloseConnection(ushort streamId, bool notifyPeer)
    {
        if (!_connections.TryRemove(streamId, out var conn)) return;
        conn.Dispose();
        conn.ToSocket.Writer.TryComplete();
        if (notifyPeer)
        {
            _ = SendCloseAsync(streamId);
        }
    }

    private async Task SendCloseAsync(ushort streamId)
    {
        try { await _session.SendPortForwardAsync(streamId, PortForwardCodec.Close()).ConfigureAwait(false); }
        catch { /* 会话可能已经结束 */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _session.PortForwardReceived -= OnMessage; } catch { }
        foreach (var id in _connections.Keys)
            CloseConnection(id, notifyPeer: false);
    }

    private sealed class HostConn : IDisposable
    {
        public ushort StreamId { get; }
        public TcpClient Client { get; }
        public Channel<byte[]> ToSocket { get; } = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        public bool Closed { get; private set; }

        public HostConn(ushort streamId, TcpClient client)
        {
            StreamId = streamId;
            Client = client;
        }

        public void Dispose()
        {
            if (Closed) return;
            Closed = true;
            try { Client.Dispose(); } catch { }
            ToSocket.Writer.TryComplete();
        }
    }
}

/// <summary>
/// 控制端端口映射：在本机监听端口，把每条连接经加密会话转给被控端。
///
/// 会话生命周期内可以随时增删规则；会话结束由宿主 Dispose 统一收尾。
/// 监听默认只绑 127.0.0.1（只有本机能用），规则里显式打开 LanAccess 才绑 0.0.0.0。
/// </summary>
public sealed class PortForwardClient : IAsyncDisposable
{
    private const int MaxConnections = 32;
    private const int ReadChunk = 16 * 1024;
    private const int PendingBufferLimit = 1024 * 1024;

    private readonly RemoteSession _session;
    private readonly ConcurrentDictionary<ushort, GuestConn> _connections = new();
    private readonly Dictionary<int, Listener> _listeners = new();
    private readonly object _gate = new();
    private int _nextId;
    private bool _disposed;

    /// <summary>状态变化（可直接显示在 UI 的状态行）。</summary>
    public event Action<string>? StatusChanged;

    public PortForwardClient(RemoteSession session)
    {
        _session = session;
        _session.PortForwardReceived += OnMessage;
    }

    public bool IsRunning(int localPort)
    {
        lock (_gate) return _listeners.ContainsKey(localPort);
    }

    public IReadOnlyList<int> RunningPorts
    {
        get { lock (_gate) return _listeners.Keys.ToArray(); }
    }

    /// <summary>启动一条规则的本机监听。返回 false 时 error 说明原因。</summary>
    public bool Start(PortForwardRule rule, out string? error)
    {
        error = null;
        if (_disposed) { error = "会话已结束"; return false; }
        if (rule.LocalPort is < 1 or > 65535 || rule.RemotePort is < 1 or > 65535)
        {
            error = "端口必须在 1–65535 之间";
            return false;
        }

        lock (_gate)
        {
            if (_listeners.ContainsKey(rule.LocalPort))
            {
                error = $"本机端口 {rule.LocalPort} 已在映射中";
                return false;
            }

            var listener = new TcpListener(
                rule.LanAccess ? IPAddress.Any : IPAddress.Loopback, rule.LocalPort);
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                error = $"无法监听本机端口 {rule.LocalPort}：{ex.Message}";
                return false;
            }

            var l = new Listener(listener, rule);
            _listeners[rule.LocalPort] = l;
            _ = Task.Run(() => AcceptLoopAsync(l));
        }

        var bind = rule.LanAccess ? "0.0.0.0" : "127.0.0.1";
        AppLog.Info($"端口映射已启动：{bind}:{rule.LocalPort} → 被控端 {rule.RemotePort}");
        StatusChanged?.Invoke($"已启动 {bind}:{rule.LocalPort} → 远端 {rule.RemotePort}");
        return true;
    }

    public void Stop(int localPort)
    {
        Listener? listener = null;
        lock (_gate)
        {
            if (_listeners.Remove(localPort, out var l)) listener = l;
        }
        if (listener is null) return;

        try { listener.Cancel(); } catch { }
        try { listener.Server.Stop(); } catch { }

        // 这条规则下的连接一并结束（否则远端会一直以为连接还在）
        foreach (var kv in _connections.ToArray())
        {
            if (kv.Value.LocalPort != localPort) continue;
            CloseConnection(kv.Key, notifyPeer: true);
        }

        AppLog.Info($"端口映射已停止：本机 {localPort}");
        StatusChanged?.Invoke($"已停止本机 {localPort}");
    }

    public void StopAll()
    {
        int[] ports;
        lock (_gate) ports = _listeners.Keys.ToArray();
        foreach (var p in ports) Stop(p);
    }

    private async Task AcceptLoopAsync(Listener listener)
    {
        while (!listener.Token.IsCancellationRequested && !_disposed)
        {
            TcpClient client;
            try
            {
                client = await listener.Server.AcceptTcpClientAsync(listener.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }

            if (_connections.Count >= MaxConnections)
            {
                try { client.Dispose(); } catch { }
                StatusChanged?.Invoke($"连接数已达上限（{MaxConnections}），已拒绝新连接");
                continue;
            }

            client.NoDelay = true;
            var id = AllocateId();
            var conn = new GuestConn(id, listener.Rule, client);
            _connections[id] = conn;

            try
            {
                await _session.SendPortForwardAsync(id,
                    PortForwardCodec.Open((ushort)listener.Rule.RemotePort)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Warn("端口映射 Open 发送失败：" + ex.Message);
                CloseConnection(id, notifyPeer: false);
                continue;
            }

            _ = Task.Run(() => WriteLoopAsync(conn));
            _ = Task.Run(() => ReadLoopAsync(conn));
        }
    }

    private ushort AllocateId()
    {
        for (var i = 0; i < ushort.MaxValue; i++)
        {
            var id = (ushort)Interlocked.Increment(ref _nextId);
            if (id == 0) continue;
            if (!_connections.ContainsKey(id)) return id;
        }
        return 1;
    }

    private void OnMessage(ushort streamId, PortForwardMessage message)
    {
        if (_disposed) return;
        if (!_connections.TryGetValue(streamId, out var conn)) return;

        switch (message.Op)
        {
            case PortForwardOp.OpenOk:
                conn.MarkReady();
                FlushPending(conn);
                break;

            case PortForwardOp.OpenFail:
            {
                var text = string.IsNullOrWhiteSpace(message.Message)
                    ? $"被控端拒绝映射（原因码 {message.FailureReason}）"
                    : message.Message;
                AppLog.Warn($"端口映射失败：{text}");
                StatusChanged?.Invoke(text);
                CloseConnection(streamId, notifyPeer: false);
                break;
            }

            case PortForwardOp.Data:
                if (!conn.ToClient.Writer.TryWrite(message.Data))
                    CloseConnection(streamId, notifyPeer: true);
                break;

            case PortForwardOp.Close:
                CloseConnection(streamId, notifyPeer: false);
                break;
        }
    }

    private async Task ReadLoopAsync(GuestConn conn)
    {
        var buffer = new byte[ReadChunk];
        try
        {
            var stream = conn.Client.GetStream();
            while (!conn.Closed)
            {
                var n = await stream.ReadAsync(buffer).ConfigureAwait(false);
                if (n <= 0) break;

                if (!conn.Ready)
                {
                    // 被控端还没确认连接：先缓存（最多 1MB，超了就断开，
                    // 不能让一个连上就不说话的客户端把内存吃光）
                    if (conn.PendingBytes + n > PendingBufferLimit)
                    {
                        AppLog.Warn("端口映射：对端迟迟未确认，缓存超限，断开连接");
                        break;
                    }
                    conn.Pending.Add(buffer.AsSpan(0, n).ToArray());
                    conn.PendingBytes += n;
                    continue;
                }

                await _session.SendPortForwardAsync(
                    conn.StreamId, PortForwardCodec.Data(buffer.AsSpan(0, n))).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"端口映射本机读取结束（stream {conn.StreamId}）：{ex.Message}");
        }
        finally
        {
            CloseConnection(conn.StreamId, notifyPeer: true);
        }
    }

    private async Task WriteLoopAsync(GuestConn conn)
    {
        try
        {
            var stream = conn.Client.GetStream();
            await foreach (var data in conn.ToClient.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (conn.Closed) break;
                if (data.Length == 0) continue;
                await stream.WriteAsync(data).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"端口映射本机写入结束（stream {conn.StreamId}）：{ex.Message}");
        }
        finally
        {
            CloseConnection(conn.StreamId, notifyPeer: true);
        }
    }

    /// <summary>被控端确认后把缓存的本机数据补发出去。</summary>
    private void FlushPending(GuestConn conn)
    {
        if (conn.Pending.Count == 0) return;
        var chunks = conn.Pending.ToArray();
        conn.Pending.Clear();
        conn.PendingBytes = 0;
        _ = Task.Run(async () =>
        {
            foreach (var chunk in chunks)
            {
                if (conn.Closed) return;
                try
                {
                    await _session.SendPortForwardAsync(
                        conn.StreamId, PortForwardCodec.Data(chunk)).ConfigureAwait(false);
                }
                catch { return; }
            }
        });
    }

    private void CloseConnection(ushort streamId, bool notifyPeer)
    {
        if (!_connections.TryRemove(streamId, out var conn)) return;
        conn.Dispose();
        if (notifyPeer)
        {
            _ = Task.Run(async () =>
            {
                try { await _session.SendPortForwardAsync(streamId, PortForwardCodec.Close()).ConfigureAwait(false); }
                catch { /* 会话已结束 */ }
            });
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _session.PortForwardReceived -= OnMessage; } catch { }
        StopAll();

        foreach (var id in _connections.Keys.ToArray())
            CloseConnection(id, notifyPeer: false);

        await Task.CompletedTask;
    }

    private sealed class Listener
    {
        private readonly CancellationTokenSource _cts = new();
        public TcpListener Server { get; }
        public PortForwardRule Rule { get; }
        public CancellationToken Token => _cts.Token;

        public Listener(TcpListener server, PortForwardRule rule)
        {
            Server = server;
            Rule = rule;
        }

        public void Cancel()
        {
            try { _cts.Cancel(); } catch { }
        }
    }

    private sealed class GuestConn : IDisposable
    {
        private int _ready;
        public ushort StreamId { get; }
        public PortForwardRule Rule { get; }
        public int LocalPort => Rule.LocalPort;
        public TcpClient Client { get; }
        public Channel<byte[]> ToClient { get; } = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        public List<byte[]> Pending { get; } = new();
        public int PendingBytes { get; set; }
        public bool Closed { get; private set; }
        public bool Ready => Volatile.Read(ref _ready) != 0;

        public GuestConn(ushort streamId, PortForwardRule rule, TcpClient client)
        {
            StreamId = streamId;
            Rule = rule;
            Client = client;
        }

        public void MarkReady()
        {
            if (Interlocked.Exchange(ref _ready, 1) != 0) return;
            // 由创建方（PortForwardClient）补发缓存，这里只置位
        }

        public void Dispose()
        {
            if (Closed) return;
            Closed = true;
            try { Client.Dispose(); } catch { }
            ToClient.Writer.TryComplete();
        }
    }
}



