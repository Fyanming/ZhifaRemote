using System.Buffers.Binary;
using System.Text;

namespace ZhifaRemote.Services.Udp;

/// <summary>
/// 一条端到端加密的远控链路。
/// 建立流程：UDP 连接 → 双方交换会话标识与 ECDH 公钥 → 派生 AES-256-GCM 双向密钥 → 业务消息全部加密。
/// 对外接口与旧的 TCP 会话保持一致（<c>SendAsync(byte, byte[])</c>），便于控制器平滑替换。
/// </summary>
public sealed class PeerLink : IDisposable
{
    private const byte Magic0 = 0x50; // 'P'
    private const byte Magic1 = 0x4C; // 'L'
    private const int HandshakeIntervalMs = 800;
    private const int HandshakeTimeoutMs = 10_000;

    private readonly UdpConnection _connection;
    private bool _isInitiator;
    private readonly DatagramCipher _cipher = new();
    private CancellationTokenSource? _handshakeCts;
    private string? _sessionId;
    private bool _sendFirst;
    private bool _closed;

    public PeerLink(UdpConnection connection, string? sessionId, bool isInitiator, bool isDirect)
    {
        _connection = connection;
        _sessionId = sessionId;
        _isInitiator = isInitiator;
        IsDirect = isDirect;
    }

    public bool IsDirect { get; }
    public bool IsReady { get; private set; }

    /// <summary>握手成功后确定的会话标识（被动接入方在收到对端握手包前为 null）。</summary>
    public string? SessionId => _sessionId;

    public string PeerLabel { get; set; } = "对端";
    public bool IsControlMode { get; set; } = true;
    public bool PrivacyEnabled { get; set; }
    public bool AudioEnabled { get; set; } = true;

    public event Action<byte, byte[]>? MessageReceived;
    public event Action? Ready;
    public event Action? Closed;

    /// <summary>
    /// 启动握手。<paramref name="sendFirst"/> 为 false 时只等待对端握手包（用于被动接入且尚不知会话标识的连接）。
    /// </summary>
    public void BeginHandshake(bool sendFirst = true)
    {
        _sendFirst = sendFirst;
        _connection.Received += OnPacket;
        _connection.Closed += OnConnectionClosed;
        if (sendFirst) SendHandshake();

        _handshakeCts = new CancellationTokenSource();
        _ = Task.Run(() => HandshakeLoopAsync(_handshakeCts.Token));
    }

    private async Task HandshakeLoopAsync(CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + HandshakeTimeoutMs;
        try
        {
            while (!ct.IsCancellationRequested && !IsReady && Environment.TickCount64 < deadline)
            {
                await Task.Delay(HandshakeIntervalMs, ct);
                if (!IsReady && _sendFirst) SendHandshake();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!IsReady && !_closed) Close();
        }
    }

    private void SendHandshake()
    {
        if (_closed || _sessionId is null) return;
        try
        {
            _connection.Send(BuildHandshake());
        }
        catch
        {
            // 连接已断开
        }
    }

    private byte[] BuildHandshake()
    {
        var sessionBytes = Encoding.ASCII.GetBytes(_sessionId!);
        var publicKey = _cipher.ExportPublicKey();
        var packet = new byte[4 + sessionBytes.Length + 2 + publicKey.Length];
        packet[0] = Magic0;
        packet[1] = Magic1;
        packet[2] = _isInitiator ? (byte)1 : (byte)0;
        packet[3] = (byte)sessionBytes.Length;
        sessionBytes.CopyTo(packet, 4);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4 + sessionBytes.Length), (ushort)publicKey.Length);
        publicKey.CopyTo(packet, 6 + sessionBytes.Length);
        return packet;
    }

    private void OnPacket(byte[] packet)
    {
        if (_closed) return;

        if (!_cipher.IsReady)
        {
            if (!TryParseHandshake(packet, out var sessionId, out var peerIsInitiator, out var publicKey)) return;
            if (_sessionId is null) _sessionId = sessionId;
            else if (!string.Equals(sessionId, _sessionId, StringComparison.Ordinal)) return;

            // 以对端声明的方向为准：对端是发起方，则本端就是响应方
            _isInitiator = !peerIsInitiator;

            try
            {
                _cipher.DeriveKeys(publicKey, _isInitiator);
            }
            catch
            {
                return;
            }

            IsReady = true;
            _handshakeCts?.Cancel();
            // 对端可能仍等不到我们的公钥（例如首包丢失），补发一次确保双向可用
            SendHandshake();
            Ready?.Invoke();
            return;
        }

        var plain = _cipher.Open(packet);
        if (plain is null || plain.Length < 5) return;
        var (type, payload) = Protocol.Decode(plain);
        MessageReceived?.Invoke(type, payload);
    }

    private static bool TryParseHandshake(
        byte[] packet, out string sessionId, out bool peerIsInitiator, out byte[] publicKey)
    {
        sessionId = "";
        peerIsInitiator = false;
        publicKey = Array.Empty<byte>();
        if (packet.Length < 6 || packet[0] != Magic0 || packet[1] != Magic1) return false;

        peerIsInitiator = packet[2] != 0;
        var sessionLength = packet[3];
        if (packet.Length < 4 + sessionLength + 2) return false;
        var keyLength = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4 + sessionLength));
        if (keyLength == 0 || packet.Length < 6 + sessionLength + keyLength) return false;

        sessionId = Encoding.ASCII.GetString(packet, 4, sessionLength);
        publicKey = packet.AsSpan(6 + sessionLength, keyLength).ToArray();
        return true;
    }

    public Task SendAsync(byte type, byte[] payload, bool reliable = true)
    {
        if (_closed || !IsReady) return Task.CompletedTask;
        try
        {
            var sealedBytes = _cipher.Seal(Protocol.Encode(type, payload));
            if (reliable) _connection.Send(sealedBytes);
            else _connection.SendUnreliable(sealedBytes);
        }
        catch
        {
            // 链路已断开，交由 Closed 事件收尾
        }
        return Task.CompletedTask;
    }

    private void OnConnectionClosed()
    {
        if (_closed) return;
        _closed = true;
        _handshakeCts?.Cancel();
        Closed?.Invoke();
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _handshakeCts?.Cancel();
        _connection.Close();
        Closed?.Invoke();
    }

    public void Dispose()
    {
        Close();
        _handshakeCts?.Dispose();
        _cipher.Dispose();
    }
}
