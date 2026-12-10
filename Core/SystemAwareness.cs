using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace NotchPeninsula;

/// <summary>系统感知事件的种类。绘制侧按此选图标与进度条。</summary>
public enum SystemAwarenessKind
{
    Volume,
    Muted,
    InputMethod,
    Usb,
    Wifi,
    Power
}

/// <summary>一条系统感知事件。纯数据，绘制侧不持有它。</summary>
public sealed class SystemAwarenessEvent
{
    public SystemAwarenessKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";

    /// <summary>0..1；小于 0 表示不画进度条。</summary>
    public float Progress { get; init; } = -1f;

    /// <summary>音量图标档位：0=静音 1=低 2=中 3=高；-1=非音量事件。</summary>
    public int VolumeTier { get; init; } = -1;
    /// <summary>形变起点档位（上一次音量档位）；-1=无形变。</summary>
    public int FromVolumeTier { get; init; } = -1;

    /// <summary>上岛时长，与 Toast 一致由 NotchWindow 计时。</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(3.2);
}

/// <summary>
/// 系统感知：监听音量 / 静音 / 输入法 / U 盘 / Wi-Fi / 电源变化，按发生顺序排入队列，
/// 由渲染循环逐条取出上岛。不持有任何 SkiaSharp 资源，可安全跨线程调用。
///
/// <para><b>静默模式</b>：开启时不入队、不上岛；关闭后恢复用户开关值（不改用户设置）。</para>
/// <para><b>线程</b>：状态采样在一条独立后台线程上做，队列是并发安全的；出队只在渲染线程。</para>
/// </summary>
public static class SystemAwareness
{
    private const int PollIntervalMs = 700;

    // 设备类采样（盘符枚举、WLAN 句柄）比读音量贵一个量级，按轮询次数降频；
    // 音量 / 输入法 / 电源保持 700ms 一次，保证操作即时反馈。
    private const int UsbPollDivisor = 2;    // 约 1.4s
    private const int WifiPollDivisor = 4;   // 约 2.8s

    /// <summary>用户开关（持久化 SystemAwarenessEnabled）。</summary>
    public static bool UserEnabled { get; set; }

    /// <summary>静默模式下强制关闭；用户设置保持不变。</summary>
    public static bool EffectiveEnabled => UserEnabled && !Renderer.SilentActive;

    private static readonly ConcurrentQueue<SystemAwarenessEvent> _queue = new();
    private static Thread? _thread;
    private static volatile bool _run;
    private static readonly object _threadLock = new();

    // ---- 上一次采样值（只由采样线程读写）----
    private static int _lastVolume = -1;
    private static bool _lastMute;
    private static int _lastVolumeTier = -1;   // 图标档位，供形变起点使用
    private static IntPtr _lastImeHkl;         // 输入法句柄（HKL）
    private static string _lastUsb = "";
    private static string _lastWifi = "";
    private static string _lastPower = "";
    private static bool _primed;               // 基准值是否已建立（首轮只记录，不上岛）
    private static int _tick;                  // 轮询计数，用于降频

    /// <summary>音量百分比 → 图标档位：静音 0；1-33 低 1；34-66 中 2；67-100 高 3。</summary>
    private static int VolumeTierOf(int level, bool mute) =>
        mute ? 0 : level <= 33 ? 1 : level <= 66 ? 2 : 3;

    public static void Start()
    {
        lock (_threadLock)
        {
            if (_thread != null && _thread.IsAlive) return;
            _run = true;
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "NPS-SystemAwareness",
                Priority = ThreadPriority.BelowNormal
            };
            _thread.Start();
            Logger.Info("[系统感知] 采样线程已启动");
        }
    }

    public static void Stop()
    {
        lock (_threadLock)
        {
            _run = false;
            var t = _thread;
            if (t != null && t.IsAlive && !t.Join(1500))
                Logger.Warn("[系统感知] 采样线程未在 1.5s 内退出（后台线程，迟早自行结束）");
            _thread = null;
        }
        Clear();
    }

    public static void Clear()
    {
        while (_queue.TryDequeue(out _)) { }
    }

    /// <summary>渲染线程取一条；没有就返回 null。静默模式下直接丢弃并清空。</summary>
    public static SystemAwarenessEvent? Take()
    {
        if (!EffectiveEnabled)
        {
            if (!_queue.IsEmpty) Clear();
            return null;
        }
        return _queue.TryDequeue(out var e) ? e : null;
    }

    /// <summary>是否有待上岛事件（渲染循环据此避免空转）。</summary>
    public static bool HasPending => EffectiveEnabled && !_queue.IsEmpty;

    private static void Enqueue(SystemAwarenessEvent e)
    {
        if (!EffectiveEnabled) return;
        // 队列上限：用户连续拖动音量时不能把岛变成播报机。
        if (_queue.Count >= 12) return;
        _queue.Enqueue(e);
    }

    private static void Loop()
    {
        while (_run)
        {
            try { Sample(); }
            catch (Exception ex) { Logger.Debug($"[系统感知] 采样异常：{ex.Message}"); }

            for (int i = 0; i < PollIntervalMs / 50 && _run; i++) Thread.Sleep(50);
        }
        Logger.Info("[系统感知] 采样线程已退出");
    }

    private static void Sample()
    {
        _tick++;
        try { SampleAudio(); } catch { }
        try { SampleInputMethod(); } catch { }
        // 首轮必须全量采样：_primed 置位后各状态就靠这一轮建立的基准值比较。
        if (!_primed || _tick % UsbPollDivisor == 0) { try { SampleUsb(); } catch { } }
        if (!_primed || _tick % WifiPollDivisor == 0) { try { SampleWifi(); } catch { } }
        try { SamplePower(); } catch { }
        _primed = true;
    }

    // ---- 音量 / 静音：NAudio 默认渲染设备 ----
    private static MMDevice? _device;
    private static MMDeviceEnumerator? _enumerator;

    private static void SampleAudio()
    {
        _enumerator ??= new MMDeviceEnumerator();
        _device ??= _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var vol = _device.AudioEndpointVolume;
        int level = (int)MathF.Round(vol.MasterVolumeLevelScalar * 100f);
        bool mute = vol.Mute;

        int tier = VolumeTierOf(level, mute);
        if (!_primed) { _lastVolume = level; _lastMute = mute; _lastVolumeTier = tier; return; }
        if (mute != _lastMute)
        {
            int fromTier = _lastVolumeTier;
            _lastMute = mute;
            _lastVolume = level;
            _lastVolumeTier = tier;
            // 取消静音本质是音量事件（Progress 就是当前音量），用 Volume 让图标与进度语义一致；
            // 否则取消静音仍按 Muted 分派，会一直显示静音图标。
            Enqueue(new SystemAwarenessEvent
            {
                Kind = mute ? SystemAwarenessKind.Muted : SystemAwarenessKind.Volume,
                Title = mute ? "已静音" : "取消静音",
                Detail = mute ? "系统音量已静音" : $"系统音量 {level}%",
                Progress = mute ? 0f : level / 100f,
                VolumeTier = tier,
                FromVolumeTier = fromTier
            });
            return;
        }
        // tier 由 level + mute 派生，而 mute 已在上面单独处理，这里只需比音量数值。
        if (level != _lastVolume)
        {
            int fromTier = _lastVolumeTier;
            _lastVolume = level;
            _lastVolumeTier = tier;
            Enqueue(new SystemAwarenessEvent
            {
                Kind = SystemAwarenessKind.Volume,
                Title = $"音量 {level}%",
                Detail = "系统输出音量",
                Progress = level / 100f,
                VolumeTier = tier,
                FromVolumeTier = fromTier
            });
        }
    }

    // ---- 输入法：前台窗口线程的键盘布局 ----
    // InputLanguage.CurrentInputLanguage 读的是「调用线程自己的」布局；采样线程没有消息队列，
    // 永远拿到进程默认值，检测不到用户切换。必须取前台窗口所属线程的 HKL。
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    private static string ResolveImeName(IntPtr hkl)
    {
        try
        {
            foreach (System.Windows.Forms.InputLanguage lang in System.Windows.Forms.InputLanguage.InstalledInputLanguages)
            {
                if (lang.Handle == hkl)
                {
                    string name = lang.Culture?.NativeName ?? lang.LayoutName;
                    return string.IsNullOrWhiteSpace(name) ? lang.LayoutName : name;
                }
            }
        }
        catch { }
        return "输入法";
    }

    private static void SampleInputMethod()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return;
        IntPtr hkl = GetKeyboardLayout(GetWindowThreadProcessId(fg, IntPtr.Zero));
        // HKL 是输入法的唯一句柄；切换输入法时必然变化，同语言的不同布局也不会漏检。
        if (hkl == _lastImeHkl) return;
        _lastImeHkl = hkl;
        if (!_primed) return;

        Enqueue(new SystemAwarenessEvent
        {
            Kind = SystemAwarenessKind.InputMethod,
            Title = "输入法已切换",
            Detail = ResolveImeName(hkl)
        });
    }

    // ---- U 盘：可移动盘符集合变化 ----
    /// <summary>从「盘符|卷标」里取出卷标部分。</summary>
    private static string UsbLabel(string item)
    {
        int bar = item.IndexOf('|');
        return bar >= 0 ? item[(bar + 1)..] : item;
    }

    private static void SampleUsb()
    {
        var current = new List<string>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Removable || !d.IsReady) continue;
            string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.Name.TrimEnd('\\') : d.VolumeLabel;
            current.Add($"{d.Name}|{label}");
        }
        current.Sort(StringComparer.OrdinalIgnoreCase);
        string joined = string.Join(";", current);

        if (!_primed) { _lastUsb = joined; return; }
        if (string.Equals(joined, _lastUsb, StringComparison.Ordinal)) return;

        var prev = new HashSet<string>(_lastUsb.Split(';', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        var now = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);
        _lastUsb = joined;

        // 插入与拔出共用同一条上报路径，只有标题不同。
        static void Report(IEnumerable<string> items, string title)
        {
            foreach (string item in items)
            {
                Enqueue(new SystemAwarenessEvent
                {
                    Kind = SystemAwarenessKind.Usb,
                    Title = title,
                    Detail = UsbLabel(item)
                });
            }
        }

        Report(now.Except(prev), "已插入 U 盘");
        Report(prev.Except(now), "已拔出 U 盘");
    }

    // ---- Wi-Fi：WLAN 接口的 SSID 变化 ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_INTERFACE_INFO
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string InterfaceDescription;
        public int IsState;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOT11_SSID
    {
        public uint SSIDLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] SSID;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_ASSOCIATION_ATTRIBUTES
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
        public byte[] Bssid;
        public DOT11_SSID Ssid;
        public int BssType;
        public int PhyType;
        public int Rssi;
        public uint LinkQuality;
        [MarshalAs(UnmanagedType.U1)] public bool InRegDomain;
        public ushort BeaconPeriod;
        public ulong Timestamp;
        public ulong HostTimestamp;
        public ushort CapabilityInfo;
        public uint ChCenterFrequency;
        public ushort RateSetCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public ushort[] RateSet;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_CONNECTION_ATTRIBUTES
    {
        public int IsState;
        public int ConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;
        public WLAN_ASSOCIATION_ATTRIBUTES Association;
    }

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiated, out IntPtr handle);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern int WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);

    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
    private static extern int WlanQueryInterface(IntPtr handle, ref Guid guid, int opCode, IntPtr reserved,
        out int size, out IntPtr data, out int valueType);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr p);

    [DllImport("wlanapi.dll")]
    private static extern int WlanCloseHandle(IntPtr handle, IntPtr reserved);

    // wlan_intf_opcode_current_connection = 0，见 wlanapi.h WLAN_INTF_OPCODE
    private const int WlanIntfOpcodeCurrentConnection = 0;
    private const int WlanInterfaceStateConnected = 1;

    /// <summary>返回已连接 Wi-Fi 的 SSID；未连接 / WLAN 服务不可用返回空串。</summary>
    private static string CurrentSsid()
    {
        IntPtr h = IntPtr.Zero, list = IntPtr.Zero;
        try
        {
            // WLAN_API_VERSION_2_0，见 wlanapi.h
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out h) != 0) return "";
            if (WlanEnumInterfaces(h, IntPtr.Zero, out list) != 0) return "";

            int count = Marshal.ReadInt32(list);
            int stride = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(list, 8 + i * stride));
                if (info.IsState != WlanInterfaceStateConnected) continue;

                if (WlanQueryInterface(h, ref info.InterfaceGuid, WlanIntfOpcodeCurrentConnection,
                        IntPtr.Zero, out _, out IntPtr data, out _) != 0) continue;
                try
                {
                    var attr = Marshal.PtrToStructure<WLAN_CONNECTION_ATTRIBUTES>(data);
                    if (attr.Association.Ssid.SSIDLength == 0) continue;
                    int len = (int)Math.Min(attr.Association.Ssid.SSIDLength, 32u);
                    return System.Text.Encoding.UTF8.GetString(attr.Association.Ssid.SSID, 0, len);
                }
                finally { if (data != IntPtr.Zero) WlanFreeMemory(data); }
            }
        }
        catch { }
        finally
        {
            if (list != IntPtr.Zero) WlanFreeMemory(list);
            if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero);
        }
        return "";
    }

    private static void SampleWifi()
    {
        string ssid = CurrentSsid();
        if (!_primed) { _lastWifi = ssid; return; }
        if (string.Equals(ssid, _lastWifi, StringComparison.Ordinal)) return;
        _lastWifi = ssid;
        Enqueue(new SystemAwarenessEvent
        {
            Kind = SystemAwarenessKind.Wifi,
            Title = string.IsNullOrEmpty(ssid) ? "Wi-Fi 已断开" : "已连接 Wi-Fi",
            Detail = string.IsNullOrEmpty(ssid) ? "网络已断开" : ssid
        });
    }

    // ---- 电源：电池百分比 + 充放电状态 ----
    private static void SamplePower()
    {
        var ps = System.Windows.Forms.SystemInformation.PowerStatus;
        int pct = (int)MathF.Round(ps.BatteryLifePercent * 100f);
        if (pct < 0 || pct > 100) pct = -1;
        bool charging = ps.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
        string state = $"{pct}|{charging}";

        if (!_primed) { _lastPower = state; return; }
        if (string.Equals(state, _lastPower, StringComparison.Ordinal)) return;
        _lastPower = state;

        Enqueue(new SystemAwarenessEvent
        {
            Kind = SystemAwarenessKind.Power,
            Title = charging ? "正在充电" : "使用电池",
            Detail = pct >= 0 ? $"电量 {pct}%" : "电源状态变化",
            Progress = pct >= 0 ? pct / 100f : -1f
        });
    }
}
