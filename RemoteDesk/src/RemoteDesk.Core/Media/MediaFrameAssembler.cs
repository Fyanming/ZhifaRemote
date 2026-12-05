using RemoteDesk.Core.Protocol;

namespace RemoteDesk.Core.Media;

/// <summary>
/// 同一轮画面发送可能被拆成多个媒体包。这里按“组”跟踪是否收齐。
/// UDP 允许乱序，因此序号不连续本身不算丢包；只有切换到下一组时旧组仍缺包，
/// 或当前组超过 timeout 仍未收齐，才通知上层请求全量刷新。
/// </summary>
public sealed class MediaFrameAssembler
{
    private sealed class Group
    {
        public required uint Id;
        public required bool[] Got;
        public int Received;
        public long LastActivityTick;
    }

    private readonly object _gate = new();
    private Group? _current;

    /// <summary>尾包丢失后，无需等下一轮画面即可发现并请求全量刷新。</summary>
    public int TimeoutMs { get; init; } = 700;

    public bool Add(MediaPacket packet)
    {
        lock (_gate)
        {
            // v4.0.0 之前的包没有组信息：保持旧行为。
            if (packet.GroupCount == 0)
            {
                _current = null;
                return false;
            }
            if (packet.GroupIndex >= packet.GroupCount)
            {
                _current = null;
                return true;
            }

            var now = Environment.TickCount64;
            var refresh = false;
            if (_current is not null && _current.Id != packet.GroupId)
            {
                refresh = _current.Received < _current.Got.Length;
                _current = null;
            }

            if (_current is null)
            {
                _current = new Group
                {
                    Id = packet.GroupId,
                    Got = new bool[packet.GroupCount],
                    LastActivityTick = now,
                };
            }
            else if (_current.Got.Length != packet.GroupCount)
            {
                // 同一个组号却改变包数：发送端状态异常，要求一次全量刷新。
                refresh = true;
                _current = null;
                _current = new Group
                {
                    Id = packet.GroupId,
                    Got = new bool[packet.GroupCount],
                    LastActivityTick = now,
                };
            }

            var group = _current;
            if (!group.Got[packet.GroupIndex])
            {
                group.Got[packet.GroupIndex] = true;
                group.Received++;
            }
            group.LastActivityTick = now;

            if (group.Received == group.Got.Length) _current = null;
            return refresh;
        }
    }

    public bool Sweep()
    {
        lock (_gate)
        {
            if (_current is null ||
                Environment.TickCount64 - _current.LastActivityTick <= TimeoutMs)
                return false;
            _current = null;
            return true;
        }
    }

    public void Reset()
    {
        lock (_gate) _current = null;
    }
}
