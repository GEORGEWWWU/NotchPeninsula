using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace NotchPeninsula
{
    /// <summary>
    /// 设备连接感知（P4）：以 WMI Win32_PnPEntity 的差集为主，覆盖蓝牙 / 2.4G / 非存储 USB HID；
    /// 盘符式 U 盘仍由 SampleUsb 负责，这里按 InstanceId 排除存储类避免重复。
    /// adb 在线设备作为 Android 手机的补充来源。
    /// 采样降频，首轮只建立基准；所有失败静默吞掉，绝不影响其它感知。
    /// </summary>
    public static partial class SystemAwareness
    {
        private const int DeviceLinkPollDivisor = 4;   // 约 2.8s：插拔由 WM_DEVICECHANGE 强制立即查，轮询只做兜底
        // adb 是外部进程：以前每轮（1.4s）都 Process.Start 一次。改成只在设备变化或 15s 低频兜底才查，
        // 找不到 adb.exe 时缓存 5 分钟不再尝试。
        private const long AdbProbeIntervalMs = 15_000;
        private const long AdbMissingCacheMs = 5 * 60_000;
        private static long _lastAdbProbeMs;
        private static long _adbMissingUntilMs;
        private static readonly Stopwatch DeviceClock = Stopwatch.StartNew();
        private static Dictionary<string, string> _lastPnp = new(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _lastAdb = new(StringComparer.OrdinalIgnoreCase);
        private static bool _devicePrimed;

        // 新设备要先「站稳」再报：设备枚举过程中整条 HID 树会闪进闪出，
        // 只看一次差集就会把兄弟节点、甚至别的接收器一起当成新设备弹出来。
        private const long DeviceConfirmMs = 500;
        private static readonly Dictionary<string, long> _pnpPendingSince = new(StringComparer.OrdinalIgnoreCase);

        // 拔出一分钟再插回来：设备要先「撤出基准」才会被重新当成新设备，
        // 而「撤出」必须比「报断开」早得多 —— 否则拔了马上插回去，基准里还留着它，
        // 差集永远为空，整个流程一条通知都不发（用户实测「重新插拔没反应」）。
        private const long DeviceDetachMs = 1000;

        // 报「已断开」要等得更久：枚举抖动 / 同一 hub 上拔别的设备导致的重枚举，
        // 都会让节点离开一两秒，这时候弹「已断开」纯属噪音。
        private const long DeviceGoneConfirmMs = 2000;
        private static readonly Dictionary<string, long> _pnpGoneSince = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> _pnpGoneName = new(StringComparer.OrdinalIgnoreCase);

        // 设备变更消息（DBT_DEVNODES_CHANGED）把采样从「等下一轮」变成「立刻查」，
        // 否则用户拔了马上插回去，两次采样都没看见「不在」这个中间态，差集就是空的。
        private static volatile bool _deviceRescan;
        private static long _lastDeviceScanMs;

        /// <summary>收到 WM_DEVICECHANGE 时由窗口线程调用：下一轮采样立即查设备树。</summary>
        public static void RequestDeviceRescan() => _deviceRescan = true;

        // 只认这些类别的 PnP 设备，避免把系统里随机的枚举抖动也当成「连接」。
        // 中文系统的设备名大量是「USB 输入设备」「蓝牙」这类，必须同时收中文词，
        // 否则 2.4G 接收器与蓝牙设备会被整片漏掉。
        private static readonly Regex PnpInteresting = new(
            @"(HID|Human Interface|Keyboard|Mouse|Bluetooth|Audio|Sound|Headset|Headphone|Microphone|Phone|Android|Pointing Device|Gamepad|Controller|Webcam|Camera|输入设备|蓝牙|无线|接收器|鼠标|键盘|耳机|扬声器|麦克风|摄像头|手柄|控制器|音频|电话|指针|游戏)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PnpStorage = new(
            @"(Disk Drive|USB Storage|Mass Storage|Volume|CD-ROM|NVMe|SSD|HDD|磁盘驱动器|大容量存储|卷)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 蓝牙栈自身、系统控制器、音频端点、HID 复合节点：都是常驻节点，不是「用户接上的设备」。
        // 网络交给 SampleWifi，重复上报会让一次联网弹两条。
        private static readonly Regex PnpNoise = new(
            @"(RFCOMM|Personal Area Network|Generic Bluetooth Radio|Enumerator|枚举器|Protocol TDI|Microsoft 蓝牙|Software Device|Virtual|虚拟|Root|网络适配器|无线网卡|WLAN|Wi-?Fi|Ethernet|以太网|内存控制器|主机控制器|存储空间|SATA|AHCI|中断控制器|总线控制器|显示器音频|符合 HID 标准的(供应商定义|系统控制器|用户控制))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 「麦克风 (2- USB Audio Device)」这类是声道端点，一块声卡会裂成三四条，只留声卡本体。
        private static readonly Regex PnpAudioEndpoint = new(
            @"^(麦克风|扬声器|线路输入|Microphone|Speakers?|Line In)\s*[（(]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static partial void SampleDeviceLink()
        {
            if (!_primed) return;

            long now = Environment.TickCount64;
            // 设备消息可能连着来一串（一次插入会依次触发好几个节点变化），400ms 内只查一次。
            bool forced = _deviceRescan && now - _lastDeviceScanMs >= 400;
            if (!forced && _tick % DeviceLinkPollDivisor != 0) return;

            _deviceRescan = false;
            _lastDeviceScanMs = now;

            ApplyDeviceSnapshot(QueryPnpDevices(), now);

            // adb：Android 手机（含通过 adb 识别的设备）。节流：设备变化（forced）或每 15s 才起一次进程。
            if (forced || now - _lastAdbProbeMs >= AdbProbeIntervalMs)
            {
                _lastAdbProbeMs = now;
                var adb = QueryAdbDevices();
                foreach (string serial in adb)
                {
                    if (_lastAdb.Contains(serial)) continue;
                    ReportConnected($"Android 设备 {MaskSerial(serial)}");
                }
                _lastAdb = adb;
            }
        }

        /// <summary>
        /// 拿两轮采样做差集。基准（<see cref="_lastPnp"/>）只装「已确认连接」的设备，
        /// 增量维护：新设备确认通过才进基准，设备撤出就删 —— 绝不能整份覆盖成当轮快照，
        /// 那样新设备下一轮已经在基准里，永远等不到确认，一条通知都发不出来。
        /// </summary>
        private static void ApplyDeviceSnapshot(Dictionary<string, string> current, long now)
        {
            if (!_devicePrimed)
            {
                _lastPnp = new Dictionary<string, string>(current, StringComparer.OrdinalIgnoreCase);
                _lastAdb = QueryAdbDevices();
                _lastAdbProbeMs = now;   // 首轮已查过，避免同一轮 SampleDeviceLink 再起一次 adb
                _devicePrimed = true;
                // 基准里已有的设备就是「当前接着的设备」：汇总成一条上报，
                // 否则用户开机时就插着的键鼠/蓝牙在岛上永远看不见。
                ReportInventory(current);
                return;
            }

            // ① 缺席计时：基准里的设备，以及已经撤出基准但还没报「已断开」的设备都要推进。
            var vanished = new List<string>();
            var watched = new List<string>(_lastPnp.Keys);
            foreach (string key in _pnpGoneSince.Keys)
                if (!_lastPnp.ContainsKey(key)) watched.Add(key);

            foreach (string key in watched)
            {
                if (current.ContainsKey(key)) continue;

                if (!_pnpGoneSince.TryGetValue(key, out long since))
                {
                    _pnpGoneSince[key] = now;
                    if (_lastPnp.TryGetValue(key, out string? known)) _pnpGoneName[key] = known;
                    continue;
                }

                long gone = now - since;
                if (gone >= DeviceDetachMs) _lastPnp.Remove(key);
                if (gone < DeviceGoneConfirmMs) continue;

                vanished.Add(_pnpGoneName.TryGetValue(key, out string? name) ? name : key);
                _pnpGoneSince.Remove(key);
                _pnpGoneName.Remove(key);
            }

            if (vanished.Count > 0) ReportDisconnectedGroup(vanished);

            // ② 之前缺席、这轮又回来了：闪一下（枚举抖动）就当没拔过；
            // 真拔过就让它重新走「新设备」流程，快速插回也能弹一次「已连接」。
            if (_pnpGoneSince.Count > 0)
            {
                var back = new List<string>();
                foreach (string key in _pnpGoneSince.Keys)
                    if (current.ContainsKey(key)) back.Add(key);

                foreach (string key in back)
                {
                    long absent = now - _pnpGoneSince[key];
                    _pnpGoneSince.Remove(key);
                    _pnpGoneName.Remove(key);
                    if (absent >= DeviceDetachMs) _lastPnp.Remove(key);
                }
            }

            // ③ 新设备：先在树上站稳 DeviceConfirmMs 才报（枚举中间态会闪进闪出）。
            var newly = new List<string>();
            foreach (var kv in current)
            {
                if (_lastPnp.ContainsKey(kv.Key))
                {
                    _pnpPendingSince.Remove(kv.Key);
                    continue;
                }

                if (!_pnpPendingSince.TryGetValue(kv.Key, out long since))
                {
                    _pnpPendingSince[kv.Key] = now;      // 第一次看见：先记账，不报
                    continue;
                }
                if (now - since < DeviceConfirmMs) continue;

                newly.Add(kv.Value);
                _pnpPendingSince.Remove(kv.Key);
                _lastPnp[kv.Key] = kv.Value;
            }

            if (newly.Count > 0) ReportConnectedGroup(newly);

            // ④ 候选项这轮没出现（枚举收回 / 又拔掉了）：丢出候选表，别挂着等确认。
            if (_pnpPendingSince.Count > 0)
            {
                var drop = new List<string>();
                foreach (string key in _pnpPendingSince.Keys)
                    if (!current.ContainsKey(key)) drop.Add(key);
                foreach (string key in drop) _pnpPendingSince.Remove(key);
            }
        }

        /// <summary>
        /// 一次采样里新出现的设备合成一条：一次插拔往往同时枚举出键盘 / 鼠标 / 输入设备好几个节点，
        /// 逐条发会把感知条刷成一片，也让「到底接了几个」看不出来。
        /// </summary>
        private static void ReportConnectedGroup(List<string> names)
        {
            if (names.Count == 0) return;

            var uniq = new List<string>(3);
            foreach (string n in names)
            {
                if (uniq.Exists(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase))) continue;
                if (uniq.Count >= 3) break;
                uniq.Add(n);
            }

            string detail = string.Join(" · ", uniq);
            if (names.Count > uniq.Count) detail += $" 等 {names.Count} 项";

            Logger.Info($"[设备连接] 新设备 {names.Count} 个：{detail}");
            double secs = DeviceClock.Elapsed.TotalSeconds;
            Enqueue(new SystemAwarenessEvent
            {
                Kind = SystemAwarenessKind.DeviceLink,
                Title = "已识别设备连接",
                Detail = names.Count == 1 ? $"{uniq[0]} · {secs:0.0}s" : detail
            }, "device");
        }

        /// <summary>
        /// 一次采样里消失的设备合成一条。与「连接」对称：拔掉一个接收器会同时少掉它的
        /// 键盘 / 鼠标 / 输入设备好几个节点，但归并键相同，这里只报一件。
        /// </summary>
        private static void ReportDisconnectedGroup(List<string> names)
        {
            if (names.Count == 0) return;

            var uniq = new List<string>(3);
            foreach (string n in names)
            {
                if (uniq.Exists(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase))) continue;
                if (uniq.Count >= 3) break;
                uniq.Add(n);
            }

            string detail = string.Join(" · ", uniq);
            Logger.Info($"[设备连接] 已断开 {names.Count} 个：{detail}");
            double secs = DeviceClock.Elapsed.TotalSeconds;
            Enqueue(new SystemAwarenessEvent
            {
                Kind = SystemAwarenessKind.DeviceLink,
                Title = "设备已断开",
                Detail = names.Count == 1 ? $"{uniq[0]} · {secs:0.0}s" : detail
            }, "device");
        }

        private static void ReportConnected(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            Logger.Info($"[设备连接] 新设备：{name}");
            double secs = DeviceClock.Elapsed.TotalSeconds;
            Enqueue(new SystemAwarenessEvent
            {
                Kind = SystemAwarenessKind.DeviceLink,
                Title = "已识别设备连接",
                Detail = $"{name} · {secs:0.0}s"
            }, "device");
        }

        /// <summary>
        /// 启动时已连着的设备汇总成一条：连上时就有的东西不该隐身。
        /// 按类别计数而不是列全名 —— 一个接收器往往会枚举出键盘 / 鼠标 / 输入设备好几个节点，
        /// 报总数会虚高，分类计数反而和用户手上的设备对得上。
        /// </summary>
        private static void ReportInventory(IReadOnlyDictionary<string, string> devices)
        {
            if (devices.Count == 0) return;

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string name in devices.Values)
            {
                string cat = DeviceCategory(name);
                counts[cat] = counts.TryGetValue(cat, out int n) ? n + 1 : 1;
            }

            // 数量从多到少，最多列六类：再多会把感知条撑成一行小字。
            var ordered = new List<KeyValuePair<string, int>>(counts);
            ordered.Sort((a, b) => b.Value.CompareTo(a.Value));
            var parts = new List<string>(6);
            foreach (var kv in ordered)
            {
                if (parts.Count >= 6) break;
                parts.Add($"{kv.Key} {kv.Value}");
            }

            Enqueue(new SystemAwarenessEvent
            {
                Kind = SystemAwarenessKind.DeviceLink,
                Title = "当前已连接设备",
                Detail = string.Join(" · ", parts)
            }, "device");

            Logger.Info($"[设备连接] 基准 {devices.Count} 个设备节点：{string.Join(" · ", parts)}");
        }

        private static readonly Regex CatKeyboard = new(@"(键盘|Keyboard|Keypad)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CatMouse = new(@"(鼠标|Mouse|Pointing|触摸板|Touchpad)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CatBluetooth = new(@"(蓝牙|Bluetooth)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CatAudio = new(@"(音频|Audio|Sound|Headset|Headphone|Speaker|Microphone|耳机|扬声器|麦克风|声卡)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CatCamera = new(@"(摄像头|相机|Camera|Webcam)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CatGamepad = new(@"(手柄|Gamepad|Controller|Joystick)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex CatPhone = new(@"(手机|Phone|Android|iPhone)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // 2.4G 接收器在设备管理器里通常就叫「USB 输入设备」，单列一类才数得清。
        private static readonly Regex CatInput = new(@"(输入设备|Input Device)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string DeviceCategory(string name)
        {
            if (CatKeyboard.IsMatch(name)) return "键盘";
            if (CatMouse.IsMatch(name)) return "鼠标";
            if (CatBluetooth.IsMatch(name)) return "蓝牙";
            if (CatAudio.IsMatch(name)) return "音频";
            if (CatCamera.IsMatch(name)) return "摄像头";
            if (CatGamepad.IsMatch(name)) return "手柄";
            if (CatPhone.IsMatch(name)) return "手机";
            if (CatInput.IsMatch(name)) return "输入设备";
            return "设备";
        }

        /// <summary>
        /// 归并键 → 友好名。只保留感兴趣的类别，排除存储类。
        ///
        /// <para>走 SetupAPI 而不是 WMI：<c>Win32_PnPEntity</c> 是一条 WQL 全表查询，
        /// 七百多个设备节点要 0.7~2.5 秒，还把整条感知线程一起拖住 —— 拔插那一两秒的
        /// 中间态就整个漏掉了。SetupAPI 直接读设备树，几十毫秒返回。</para>
        ///
        /// <para>归并键用 <c>DEVPKEY_Device_ContainerId</c>（同一个物理设备的键盘 / 鼠标 /
        /// 输入设备共享它），拿不到时退回 VID/PID。<c>Win32_PnPEntity</c> 没有 ContainerID
        /// 这个属性，往 WQL 里写会让整条查询报「无效查询」—— 这条老路已经废弃。</para>
        /// </summary>
        private static Dictionary<string, string> QueryPnpDevices()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero,
                DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return result;

            var watch = Stopwatch.StartNew();
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref data); i++)
                {
                    string name = ReadDeviceName(set, ref data);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (!PnpInteresting.IsMatch(name)) continue;
                    if (PnpStorage.IsMatch(name)) continue;
                    if (PnpNoise.IsMatch(name)) continue;
                    if (PnpAudioEndpoint.IsMatch(name)) continue;

                    string key = ReadContainerId(set, ref data);
                    if (key.Length == 0) key = DeviceKeyOf(ReadInstanceId(set, ref data));
                    if (key.Length == 0) continue;

                    string trimmed = name.Trim();
                    if (result.TryGetValue(key, out string? existing) && !string.IsNullOrEmpty(existing))
                        result[key] = PreferDeviceName(existing, trimmed);
                    else
                        result[key] = trimmed;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[设备连接] SetupAPI 枚举失败：{ex.Message}");
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }

            long ms = watch.ElapsedMilliseconds;
            if (ms >= 200) Logger.Debug($"[设备连接] 枚举 {result.Count} 个节点耗时 {ms}ms");
            return result;
        }

        // ── SetupAPI：设备属性读取 ────────────────────────────────────
        // 只读注册表里的设备树，不碰 WMI / COM，几十毫秒就能枚举完全部在架设备。
        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_ALLCLASSES = 0x04;
        private const uint SPDRP_CLASS = 0x08;
        private const uint SPDRP_FRIENDLYNAME = 0x0C;
        private const uint SPDRP_DEVICEDESC = 0x00;
        private const uint DEVPROP_TYPE_GUID = 13;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY
        {
            public Guid FmtId;
            public uint Pid;
        }

        // DEVPKEY_Device_ContainerId：同一物理设备的所有接口节点共享这一个 GUID。
        private static DEVPROPKEY PkeyContainerId = new()
        {
            FmtId = new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"),
            Pid = 2
        };

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator,
            IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data,
            uint property, out uint regType, byte[]? buffer, uint size, out uint required);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern unsafe bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA data,
            ref DEVPROPKEY key, out uint propType, byte* buffer, uint size, out uint required, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern unsafe bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data,
            byte* buffer, uint size, out uint required);

        private static string ReadDevProp(IntPtr set, ref SP_DEVINFO_DATA data, uint property)
        {
            var buf = new byte[512];
            if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, property, out uint type,
                    buf, (uint)buf.Length, out _))
                return "";
            // REG_SZ = 1、REG_EXPAND_SZ = 2，其它类型对这个用途没意义
            if (type != 1 && type != 2) return "";
            return Marshal.PtrToStringUni(Marshal.UnsafeAddrOfPinnedArrayElement(buf, 0)) ?? "";
        }

        /// <summary>
        /// 设备显示名：先取 FriendlyName，没有就退回 DeviceDesc。
        /// HID 类（键盘 / 鼠标 / 2.4G 接收器的各个节点）绝大多数**没有** FriendlyName，
        /// 只读 FriendlyName 会把它们整片丢掉 —— 用户那边「重新插拔 2.4G 没反应」就是这么来的。
        /// </summary>
        private static string ReadDeviceName(IntPtr set, ref SP_DEVINFO_DATA data)
        {
            string name = ReadDevProp(set, ref data, SPDRP_FRIENDLYNAME);
            return string.IsNullOrWhiteSpace(name) ? ReadDevProp(set, ref data, SPDRP_DEVICEDESC) : name;
        }

        private static string ReadInstanceId(IntPtr set, ref SP_DEVINFO_DATA data)
        {
            var buf = new byte[512];
            unsafe
            {
                fixed (byte* p = buf)
                {
                    if (!SetupDiGetDeviceInstanceIdW(set, ref data, p, (uint)buf.Length, out _)) return "";
                    return new string((char*)p);
                }
            }
        }

        private static string ReadContainerId(IntPtr set, ref SP_DEVINFO_DATA data)
        {
            var key = PkeyContainerId;
            unsafe
            {
                byte* buf = stackalloc byte[16];
                if (!SetupDiGetDevicePropertyW(set, ref data, ref key, out uint type, buf, 16, out _, 0))
                    return "";
                if (type != DEVPROP_TYPE_GUID) return "";
                var g = *(Guid*)buf;
                // 空 GUID 与「无容器」哨兵 GUID（00000000-0000-0000-ffff-ffffffffffff）都不算容器：
                // 后者是 PS/2 键鼠、蓝牙、板载网卡这类没有物理容器的设备共用的，
                // 真按它归并，整台机器会缩成一件设备，拔插什么都看不出来。
                if (g == Guid.Empty) return "";
                if (g == NoContainerId) return "";
                return g.ToString("N");
            }
        }

        private static readonly Guid NoContainerId = new("00000000-0000-0000-ffff-ffffffffffff");

        /// <summary>
        /// 归并键：优先「VID_xxxx&amp;PID_xxxx」，其次去掉接口序号后的设备路径。
        /// 同一接收器的键盘 / 鼠标 / 用户控制设备都落到同一个键上。
        /// </summary>
        private static readonly Regex VidPid = new(
            @"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})", RegexOptions.Compiled);

        private static string DeviceKeyOf(string deviceId)
        {
            var m = VidPid.Match(deviceId);
            if (m.Success)
                return "VID_" + m.Groups[1].Value.ToUpperInvariant() + "&PID_" + m.Groups[2].Value.ToUpperInvariant();

            // 蓝牙等没有 VID/PID 的：取前三段（BTHENUM\DEV_xxx\实例）
            var parts = deviceId.Split('\\');
            return parts.Length >= 2 ? parts[0] + "\\" + parts[1] : deviceId;
        }

        // 同一件设备有几个名字时，优先用用户认得的泛称（设备管理器里那条「USB 输入设备」），
        // 否则取更短的那个 —— 长名字基本都带一堆 HID 术语。
        // 但「USB Audio Device」这种更具体的名字不能被泛称盖掉，只有 HID 术语才让位。
        private static readonly Regex HidJargon = new(@"(HID|Human Interface)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string PreferDeviceName(string a, string b)
        {
            bool ai = CatInput.IsMatch(a), bi = CatInput.IsMatch(b);
            if (ai != bi)
            {
                string input = ai ? a : b;
                string other = ai ? b : a;
                return HidJargon.IsMatch(other) ? input : other;
            }
            return b.Length < a.Length ? b : a;
        }

        /// <summary>adb devices 在线序列号集合；未安装 adb / 无设备时返回空集（静默）。</summary>
        private static HashSet<string> QueryAdbDevices()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long now = Environment.TickCount64;
            if (now < _adbMissingUntilMs) return set;   // 之前确认没有 adb.exe：冷却期内不再试
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "adb.exe",
                    Arguments = "devices",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return set;
                if (!p.WaitForExit(1500)) { try { p.Kill(); } catch { } return set; }
                string output = p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                _adbMissingUntilMs = 0;
                foreach (string line in output.Split('\n'))
                {
                    string s = line.Trim();
                    if (s.Length == 0 || s.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = s.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && parts[1].Trim().Equals("device", StringComparison.OrdinalIgnoreCase))
                        set.Add(parts[0].Trim());
                }
            }
            catch
            {
                // adb 不存在是常态：记 5 分钟冷却，别每轮都抛一次 Process.Start 异常
                _adbMissingUntilMs = now + AdbMissingCacheMs;
            }
            return set;
        }

        /// <summary>序列号只显示前后各 4 位，避免太长撑宽感知条。</summary>
        private static string MaskSerial(string serial)
        {
            if (serial.Length <= 10) return serial;
            return serial[..4] + "…" + serial[^4..];
        }
    }
}
