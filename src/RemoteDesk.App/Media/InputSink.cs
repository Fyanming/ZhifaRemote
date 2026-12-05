using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using RemoteDesk.App.Services;
using RemoteDesk.Core.Session;

namespace RemoteDesk.App.Media;

/// <summary>
/// 把收到的输入事件注入本机。
///
/// 用 SendInput 而不是 keybd_event / mouse_event：后者是废弃 API，
/// 且 UIPI 在 32/64 位、不同完整性级别的进程之间会把它们静默丢弃。
///
/// 坐标一律走「归一化绝对坐标 + MOUSEEVENTF_VIRTUALDESK」：
/// 这样多显示器、不同 DPI 都能正确落点，且不需要知道对方屏幕分辨率。
/// 相对位移映射在这里不做——它需要光标锁定，属于「游戏模式」的后续增强。
/// </summary>
public static class InputSink
{
    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    /// <summary>
    /// 已经按下但还没抬起的键。会话断开时必须统一抬起，
    /// 否则对方会陷入「Ctrl 一直按着」的状态，只能重启输入法才好。
    /// </summary>
    private static readonly ConcurrentDictionary<ushort, ushort> HeldKeys = new();
    private static uint _heldButtons;
    private static readonly object Gate = new();

    /// <summary>
    /// 注入指纹：每次注入的鼠标/键盘事件都在 dwExtraInfo 里带上这个值。
    ///
    /// 用途只有一个——让被控端（或装在它上面的钩子）能区分"用户亲自操作"和"远程注入"。
    /// 典型陷阱：如果被控端同时装了鼠标手势/连点类工具，它会把注入的移动当成真实用户动作
    /// 再加工一遍；更糟的是远程端自己往回算时无从判断事件的来源。
    /// 写死一个固定值而不是随机值：它只需要"稳定可识别"，不需要保密。
    /// </summary>
    private static readonly IntPtr InjectTag = new(unchecked((nint)0x5244534B)); // "RDSK"

    /// <summary>累计注入次数（诊断用）。</summary>
    public static long InjectedMoves;
    public static long InjectedButtons;

    // 最后一次成功注入的光标目标像素坐标（见 MoveAbsolute 的说明）。
    private static int _lastInjectedX = -1;
    private static int _lastInjectedY = -1;
    private static long _lastInjectedAt;

    /// <summary>
    /// 尝试取最后一次注入的光标目标坐标。
    /// 仅在「最近 3 秒内注入过」时有效——否则远端光标可能是本地用户/系统移动的，
    /// 我们的记账不代表真实位置，此时返回 false 让调用方回退到 GetCursorInfo。
    ///
    /// v1.2.46 把有效期从 800ms 放宽到 3s：用户停手思考/读屏时，光标的权威位置
    /// 仍然是我们最后一次注入的位置（系统不会自己移动它）。800ms 一过就回退到
    /// GetCursorInfo，在虚拟显示驱动上读回的可能是滞后值，控制端停手校正就会跳。
    /// </summary>
    /// <summary>诊断用：最后一次注入目标的可读文本（没有则返回「无」）。</summary>
    public static string LastInjectedPositionText()
    {
        var x = Volatile.Read(ref _lastInjectedX);
        var y = Volatile.Read(ref _lastInjectedY);
        if (x < 0) return "无";
        var age = Environment.TickCount64 - Volatile.Read(ref _lastInjectedAt);
        return $"({x},{y}) age={age}ms";
    }

    public static bool TryGetLastInjectedPosition(out int x, out int y)
    {
        if (_lastInjectedX >= 0 && Environment.TickCount64 - Volatile.Read(ref _lastInjectedAt) < 3000)
        {
            x = Volatile.Read(ref _lastInjectedX);
            y = Volatile.Read(ref _lastInjectedY);
            return true;
        }
        x = y = 0;
        return false;
    }

    public static void Apply(InputEvent e)
    {
        switch (e.Kind)
        {
            case InputEventKind.MouseMove:
                MoveAbsolute(e.X, e.Y);
                break;
            case InputEventKind.MouseButtonDown:
                MoveAbsolute(e.X, e.Y);
                Button(e.Button, down: true);
                break;
            case InputEventKind.MouseButtonUp:
                MoveAbsolute(e.X, e.Y);
                Button(e.Button, down: false);
                break;
            case InputEventKind.MouseWheel:
                MoveAbsolute(e.X, e.Y);
                Wheel(e.WheelDelta);
                break;
            case InputEventKind.KeyDown:
                Key(e.VirtualKey, e.ScanCode, down: true);
                break;
            case InputEventKind.KeyUp:
                Key(e.VirtualKey, e.ScanCode, down: false);
                break;
        }
    }

    /// <summary>
    /// 会话结束清理：抬起所有我们按下的键与鼠标按钮。
    /// 只抬「自己按下过的」——不能无差别 All-Up，那会把用户本机正在按的键也松掉。
    /// </summary>
    public static void ReleaseAll()
    {
        foreach (var kv in HeldKeys)
            Key(kv.Key, unchecked((ushort)(kv.Value & 0xFF)), down: false);
        HeldKeys.Clear();

        uint buttons;
        lock (Gate) { buttons = _heldButtons; _heldButtons = 0; }
        if ((buttons & 1) != 0) EmitButton(MOUSEEVENTF_LEFTUP, 0);
        if ((buttons & 2) != 0) EmitButton(MOUSEEVENTF_RIGHTUP, 0);
        if ((buttons & 4) != 0) EmitButton(MOUSEEVENTF_MIDDLEUP, 0);
        if ((buttons & 8) != 0) EmitButton(MOUSEEVENTF_XUP, XBUTTON1);
        if ((buttons & 16) != 0) EmitButton(MOUSEEVENTF_XUP, XBUTTON2);
    }

    /// <summary>
    /// 按位掩码纠正按键状态：只抬起"本机按着但控制端说没按"的键。
    ///
    /// 为什么需要它：拖拽是"按下 → 移动 → 抬起"三段。抬起那一段如果丢了
    /// （UDP 丢包、控制端在窗口外松手、控制端崩溃），本机就永远停在"左键按着"，
    /// 之后所有点击都被系统当成拖拽的一部分——用户看到的就是"再也拖不动、点也没反应"，
    /// 只能断开重连。这条纠偏线是幂等的：掩码里还有的键绝不动。
    /// </summary>
    /// <summary>
    /// 只在"本来就按着"时才发的按钮抬起，用于救急释放。
    ///
    /// 为什么不直接调 Button(kind, down:false)：SendInput 发一个 LEFTUP，
    /// 系统会把它当成一次完整的"点击结束"，如果本机其实没按着，某些程序会收到一次
    /// 莫名的 MouseUp 甚至触发点击。这里按内部记账判断，只放掉真的按着的那些。
    /// </summary>
    public static void ReleaseIfHeld(MouseButtonKind kind)
    {
        uint bit = kind switch
        {
            MouseButtonKind.Left => 1,
            MouseButtonKind.Right => 2,
            MouseButtonKind.Middle => 4,
            MouseButtonKind.X1 => 8,
            _ => 16,
        };

        lock (Gate)
        {
            if ((_heldButtons & bit) == 0) return;
        }
        Button(kind, down: false);
    }

    /// <summary>本机当前按着的鼠标按键位掩码（诊断用）。</summary>
    public static byte HeldButtonMask()
    {
        lock (Gate) return (byte)(_heldButtons & 0x1F);
    }

    public static void ReconcileButtons(byte desiredMask)
    {
        uint bits;
        lock (Gate) bits = _heldButtons;

        // 位掩码 → 内部按下标志，两者编码一致（1/2/4/8/16）
        if ((bits & ~desiredMask & 1) != 0) EmitButton(MOUSEEVENTF_LEFTUP, 0);
        if ((bits & ~desiredMask & 2) != 0) EmitButton(MOUSEEVENTF_RIGHTUP, 0);
        if ((bits & ~desiredMask & 4) != 0) EmitButton(MOUSEEVENTF_MIDDLEUP, 0);
        if ((bits & ~desiredMask & 8) != 0) EmitButton(MOUSEEVENTF_XUP, XBUTTON1);
        if ((bits & ~desiredMask & 16) != 0) EmitButton(MOUSEEVENTF_XUP, XBUTTON2);

        lock (Gate) _heldButtons &= desiredMask;
    }

    // ===================== 注入为何无效 =====================
    //
    // SendInput 有一个很不友好的特性（微软文档原话）：被 UIPI 拦截时，
    // 返回值和 GetLastError 都不会反映失败——它照样返回 1，事件却被悄悄丢弃。
    // 实测就是这样：被控端前台是一个「以管理员身份运行」的窗口，
    // 本进程是普通权限，注入 100% 无效，但任何 API 都说"成功"。
    // 表现是「画面正常、鼠标键盘完全没反应、重连多少次都一样」，
    // 而日志里全是干干净净的收发记录，根本无从判断。
    // 所以这里不再从注入结果找原因，而是直接看环境：前台窗口的权限、是否在安全桌面。

    /// <summary>本进程是否以管理员权限（已提权）运行。</summary>
    public static bool IsElevated { get; } = ReadOwnElevation();

    /// <summary>上次 SendInput 返回 0 的时刻（节流日志用）。</summary>
    private static long _lastInjectFailLogAt;

    /// <summary>
    /// 当前「注入为什么不生效」。返回 null 表示环境正常。
    /// 结果给控制端看，所以文案要直接说明原因和怎么办。
    /// </summary>
    public static string? BlockReason(out byte code)
    {
        code = ControlCodec.HostNoticeReason.Ok;

        // 1) 安全桌面：锁屏 / UAC 确认框。用户态的任何注入都进不去，提权也没用。
        if (IsSecureDesktop())
        {
            code = ControlCodec.HostNoticeReason.SecureDesktop;
            return "被控端处于锁屏或 UAC 确认界面，暂时无法远程操作。解锁或确认后会自动恢复。";
        }

        // 2) 前台窗口是管理员权限进程，而本进程不是 → UIPI 静默丢弃全部输入。
        //    这是最具体的场景，优先报告，让控制端知道到底哪个窗口挡住了。
        if (!IsElevated && ForegroundIsElevated(out var fgTitle, out var fgProc))
        {
            code = ControlCodec.HostNoticeReason.ForegroundElevated;
            var name = string.IsNullOrWhiteSpace(fgTitle) ? fgProc : $"「{fgTitle}」({fgProc})";
            return $"无法操控：被控端前台窗口 {name} 是管理员权限，系统已拦截远程输入。"
                   + "请在被控端退出该窗口，或以管理员身份重新运行 RemoteDesk（设置 → 安全）。";
        }

        // 3) 本进程自身普通权限：即使前台是普通窗口（注入能进），也明确提示潜在问题。
        //    用户双击桌面裸 exe 起的就是普通实例，把最高权限计划任务实例挤下线——
        //    这是「鼠标乱跳 / 键盘没反应」最常见却最容易被忽视的根因。
        if (!IsElevated)
        {
            code = ControlCodec.HostNoticeReason.HostNotElevated;
            return "被控端当前以普通权限运行，部分操控会被系统拦截。"
                   + "请在被控电脑打开 RemoteDesk → 设置 → 安全 →「以管理员身份重启」，"
                   + "重启后即可正常操控。";
        }

        return null;
    }

    private static string? _fgCache;
    private static bool _fgElevatedCache;
    private static long _fgCacheAt;

    /// <summary>
    /// 前台窗口是否属于已提权进程。结果缓存 500ms：
    /// 看门狗 2 秒查一次，而每次查询要开句柄、读令牌，没必要重复做。
    /// </summary>
    private static bool ForegroundIsElevated(out string title, out string processName)
    {
        title = "";
        processName = "";
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;

            GetWindowThreadProcessId(fg, out var pid);
            var sb = new System.Text.StringBuilder(256);
            GetWindowText(fg, sb, 256);
            title = sb.ToString();
            try { processName = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; }
            catch { processName = "pid " + pid; }

            var now = Environment.TickCount64;
            if (_fgCache == title + "\0" + processName && now - _fgCacheAt < 500) return _fgElevatedCache;

            _fgCache = title + "\0" + processName;
            _fgCacheAt = now;
            _fgElevatedCache = ReadElevation(pid);
            return _fgElevatedCache;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool ReadOwnElevation()
    {
        try { return ReadElevation((uint)Environment.ProcessId); }
        catch { return false; }
    }

    private static bool ReadElevation(uint pid)
    {
        // PROCESS_QUERY_LIMITED_INFORMATION：只要能开令牌就够，不要求 PROCESS_ALL_ACCESS
        var proc = OpenProcess(0x1000, false, pid);
        if (proc == IntPtr.Zero) return false;
        try
        {
            if (!OpenProcessToken(proc, 0x0008 /*TOKEN_QUERY*/, out var tok)) return false;
            try
            {
                return GetTokenInformation(tok, 20 /*TokenElevation*/, out var elevated, 4, out _) && elevated != 0;
            }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(proc); }
    }

    private static bool IsSecureDesktop()
    {
        // 能打开输入桌面且名字是 Default 才是用户桌面；打不开（UAC / 锁屏占用）或在别的桌面都算安全桌面。
        var desk = OpenInputDesktop(0, false, 0x0001 /*DESKTOP_READOBJECTS*/);
        if (desk == IntPtr.Zero) return true;
        try
        {
            var sb = new System.Text.StringBuilder(64);
            if (!GetUserObjectInformation(desk, 2 /*UOI_NAME*/, sb, 64, out _)) return false;
            var name = sb.ToString();
            return !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desk); }
    }

    /// <summary>
    /// 会话建立时的「系统级」残留清理。
    ///
    /// <see cref="ReleaseAll"/> 只抬「记账里按着的」键。但系统本身的按键状态才是真相：
    /// 一次 Down 在 UDP 上晚于 Up 到达（两条链路时序不同步）、或进程曾在按着键时被强杀，
    /// 都会让系统停在「左键按着」而我们的账本上什么都没有——ReleaseAll 什么也不做，
    /// 用户重连后依然点不动。这里直接问系统（GetAsyncKeyState），把系统认为按着、
    /// 而账本不知道的鼠标键与修饰键抬掉。只碰这 10 个键，不碰普通字符键。
    /// </summary>
    public static void RecoverRealState()
    {
        var recovered = new List<string>();

        if (IsDown(0x01) && !HeldButton(1)) { EmitButton(MOUSEEVENTF_LEFTUP, 0); recovered.Add("左键"); }
        if (IsDown(0x02) && !HeldButton(2)) { EmitButton(MOUSEEVENTF_RIGHTUP, 0); recovered.Add("右键"); }
        if (IsDown(0x04) && !HeldButton(4)) { EmitButton(MOUSEEVENTF_MIDDLEUP, 0); recovered.Add("中键"); }
        if (IsDown(0x05) && !HeldButton(8)) { EmitButton(MOUSEEVENTF_XUP, XBUTTON1); recovered.Add("X1"); }
        if (IsDown(0x06) && !HeldButton(16)) { EmitButton(MOUSEEVENTF_XUP, XBUTTON2); recovered.Add("X2"); }

        ReleaseModifierIfDown(0x10, "Shift", recovered);
        ReleaseModifierIfDown(0x11, "Ctrl", recovered);
        ReleaseModifierIfDown(0x12, "Alt", recovered);
        ReleaseModifierIfDown(0x5B, "左Win", recovered);
        ReleaseModifierIfDown(0x5C, "右Win", recovered);

        if (recovered.Count > 0)
            AppLog.Warn($"检测到系统残留的按下状态，已释放：{string.Join("、", recovered)}");
    }

    private static bool HeldButton(uint bit)
    {
        lock (Gate) return (_heldButtons & bit) != 0;
    }

    private static void ReleaseModifierIfDown(int vk, string name, List<string> recovered)
    {
        if (!IsDown(vk)) return;
        // 账本里记着的由 ReleaseAll 负责；这里只补账本外的
        if (HeldKeys.TryGetValue((ushort)vk, out _)) return;
        Key((ushort)vk, 0, down: false);
        recovered.Add(name);
    }

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>SendInput 的返回值只有一种情况有意义：0 = 一条都没进队列。</summary>
    private static void Emit(INPUT[] inputs)
    {
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent == (uint)inputs.Length) return;

        var now = Environment.TickCount64;
        if (now - _lastInjectFailLogAt > 5000)
        {
            _lastInjectFailLogAt = now;
            AppLog.Warn($"输入注入被系统拒绝（SendInput 返回 0）：{BlockReason(out _) ?? "原因未知"}");
        }
    }

    private static void MoveAbsolute(ushort nx, ushort ny)
    {
        // 主路径：归一化 0..65535 → 虚拟桌面像素，SetCursorPos 精确定位。
        // 控制端发的 nx/ny 就是按「0..65535 对应整个虚拟桌面」归一化的（见 TryMapSegment），
        // 这里用同样的虚拟桌面矩形反算回像素，两端口径一致。
        RefreshVirtualDesktop();
        var px = _virtX + (int)Math.Round(nx / 65535.0 * (_virtW - 1));
        var py = _virtY + (int)Math.Round(ny / 65535.0 * (_virtH - 1));
        if (SetCursorPos(px, py))
        {
            // 记录注入目标：GetCursorInfo 读回光标位置有滞后（虚拟显示驱动上尤其明显，
            // 实测 SetCursorPos(640,400) 后立即读回是上一次的坐标），
            // 光标帧改用这个「我们确切知道的目标位置」，避免回报旧坐标导致控制端光标乱跳。
            Interlocked.Exchange(ref _lastInjectedX, px);
            Interlocked.Exchange(ref _lastInjectedY, py);
            Volatile.Write(ref _lastInjectedAt, Environment.TickCount64);
            InjectedMoves++;
            return;
        }

        // 兜底：极少数环境 SetCursorPos 被拒（如自定义输入桌面），回退旧的 SendInput 绝对坐标。
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = nx,
                    dy = ny,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = InjectTag,
                },
            },
        };
        Emit(new[] { input });
        // 兜底路径同样记账：光标回报以「我们让它去哪」为准，否则会回退到滞后的 GetCursorInfo。
        Interlocked.Exchange(ref _lastInjectedX, px);
        Interlocked.Exchange(ref _lastInjectedY, py);
        Volatile.Write(ref _lastInjectedAt, Environment.TickCount64);
        InjectedMoves++;
    }

    private static void Button(MouseButtonKind kind, bool down)
    {
        uint flag;
        uint data = 0;
        uint bit;

        switch (kind)
        {
            case MouseButtonKind.Left:
                flag = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; bit = 1; break;
            case MouseButtonKind.Right:
                flag = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; bit = 2; break;
            case MouseButtonKind.Middle:
                flag = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; bit = 4; break;
            case MouseButtonKind.X1:
                flag = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = XBUTTON1; bit = 8; break;
            case MouseButtonKind.X2:
                flag = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = XBUTTON2; bit = 16; break;
            default:
                return;
        }

        lock (Gate)
        {
            if (down) _heldButtons |= bit;
            else _heldButtons &= ~bit;
        }

        EmitButton(flag, data);
    }

    private static void EmitButton(uint flag, uint data)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag, mouseData = data, dwExtraInfo = InjectTag } },
        };
        Emit(new[] { input });
        InjectedButtons++;
    }

    private static void Wheel(short delta)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                // mouseData 是有符号的（上滚 +120），要按位保留符号再转 uint
                mi = new MOUSEINPUT
                {
                    dwFlags = MOUSEEVENTF_WHEEL,
                    mouseData = unchecked((uint)(int)delta),
                    dwExtraInfo = InjectTag,
                },
            },
        };
        Emit(new[] { input });
    }

    private static void Key(ushort vk, ushort scan, bool down)
    {
        if (down) HeldKeys[vk] = unchecked((ushort)(scan & 0xFF));
        else HeldKeys.TryRemove(vk, out _);

        // 有扫描码就优先用扫描码：全屏程序、部分游戏与 RemoteApp 只认扫描码，
        // 而且扫描码能区分左右 Shift / Ctrl（VK 不能）。
        var useScan = scan != 0;
        var flags = (useScan ? KEYEVENTF_SCANCODE : 0u) | (down ? 0u : KEYEVENTF_KEYUP);
        if (IsExtended(vk)) flags |= KEYEVENTF_EXTENDEDKEY;

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = useScan ? (ushort)0 : vk,
                    wScan = useScan ? scan : (ushort)0,
                    dwFlags = flags,
                    dwExtraInfo = InjectTag,
                },
            },
        };
        Emit(new[] { input });
    }

    /// <summary>这些键在扫描码注入时必须带扩展位，否则会被解释成小键盘的对应键。</summary>
    private static bool IsExtended(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or
        0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5;

    // ---------- Win32 ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    // ---------- 光标定位 ----------
    // v1.2.44：放弃 MOUSEEVENTF_ABSOLUTE|VIRTUALDESK 作为主路径。目标服务器的虚拟显示驱动上
    // 该模式完全失效——dx=0/dy=0 光标不动，任何非零值都被钉到屏幕右下角（现场实测）。
    // 键盘走 VK 码不受影响，只有鼠标中招，正是「鼠标乱跳 / 远端不动」的根因。
    // SetCursorPos 直接给像素坐标，实测精确可靠（见 injprobe 对照实验）。
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    // 虚拟桌面矩形缓存：分辨率变化时自动刷新（比较宽高，变了就重取原点）。
    private static int _virtW, _virtH, _virtX, _virtY;
    private static long _virtCacheAt;

    private static void RefreshVirtualDesktop()
    {
        // 1000Hz 鼠标下不希望每次都 P/Invoke 四次：每 2 秒刷新一次即可跟上分辨率切换。
        var now = Environment.TickCount64;
        if (_virtW != 0 && now - _virtCacheAt < 2000) return;
        _virtX = GetSystemMetrics(SM_XVIRTUALSCREEN);
        _virtY = GetSystemMetrics(SM_YVIRTUALSCREEN);
        _virtW = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        _virtH = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (_virtW <= 0 || _virtH <= 0) { _virtW = 1920; _virtH = 1080; _virtX = _virtY = 0; }
        _virtCacheAt = now;
    }

    // ---------- 环境：前台窗口权限 / 输入桌面 / 系统按键状态 ----------
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr h);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr h, int index, System.Text.StringBuilder pv, int nLength, out int needed);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, out int information, int length, out int returnLength);
}

