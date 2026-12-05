namespace RemoteDesk.Core;

/// <summary>
/// Core 层的日志出口。Core 不认识应用层的 AppLog（也不该认识），
/// 由应用启动时把 Sink 挂上；没挂时所有调用都是空操作。
/// </summary>
public static class CoreLog
{
    /// <summary>参数：消息、是否为 Info 级（false = Debug）。</summary>
    public static Action<string, bool>? Sink { get; set; }

    public static void Debug(string message) => Sink?.Invoke(message, false);

    public static void Info(string message) => Sink?.Invoke(message, true);
}
