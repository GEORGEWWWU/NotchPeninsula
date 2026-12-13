using System;
using System.Threading;

namespace NotchPeninsula
{
    internal static unsafe partial class DeviceBattery
    {
        /// <summary>
        /// 一个 HID collection 的读写会话。
        ///
        /// <para>Windows 上有两条互相独立的通路，必须都准备好：
        /// ① <b>中断/控制写 + 中断读</b>（WriteFile / ReadFile，overlapped，超时用 CancelIoEx）；
        /// ② <b>Feature 读写</b>（HidD_SetFeature / HidD_GetFeature，同步调用）。
        /// 键盘鼠标的顶层集合被系统独占，只能以 access=0 打开做 ②，这时 ① 全部不可用。</para>
        ///
        /// <para>报文缓冲区一律「首字节 = report id」，与厂商协议帧的布局一致。</para>
        /// </summary>
        internal sealed class HidSession : IDisposable
        {
            private const int FeatureGuard = 8;   // HidD_*Feature 偶尔比 caps 多要一个字节

            private IntPtr _io = new(-1);         // 读写句柄（overlapped）
            private IntPtr _ctl = new(-1);        // 只读/Feature 句柄（access=0）

            public readonly HidIface Iface;
            public readonly int InputLen;
            public readonly int OutputLen;
            public readonly int FeatureLen;
            public bool CanRead { get; }
            public bool CanWrite { get; }
            public bool CanFeature { get; }

            private HidSession(HidIface iface, int inLen, int outLen, int featureLen,
                IntPtr io, IntPtr ctl, bool canRead, bool canWrite, bool canFeature)
            {
                Iface = iface;
                InputLen = inLen;
                OutputLen = outLen;
                FeatureLen = featureLen;
                _io = io;
                _ctl = ctl;
                CanRead = canRead;
                CanWrite = canWrite;
                CanFeature = canFeature;
            }

            public static HidSession? Open(HidIface iface)
            {
                // 先按读写打开：能拿到中断读写才是完整的
                IntPtr io = CreateFileW(iface.Path, GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (io == new IntPtr(-1)) io = IntPtr.Zero;

                // 系统独占的键鼠集合只能 access=0；Feature 读写照样可用
                IntPtr ctl = CreateFileW(iface.Path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (ctl == new IntPtr(-1)) ctl = IntPtr.Zero;

                if (io == IntPtr.Zero && ctl == IntPtr.Zero) return null;

                IntPtr probe = io != IntPtr.Zero ? io : ctl;
                var attrs = new HIDD_ATTRIBUTES { Size = (uint)sizeof(HIDD_ATTRIBUTES) };
                if (!HidD_GetAttributes(probe, out attrs) || !HidD_GetPreparsedData(probe, out IntPtr preparsed))
                {
                    CloseHandle(io);
                    CloseHandle(ctl);
                    return null;
                }

                try
                {
                    if (HidP_GetCaps(preparsed, out var caps) != HIDP_STATUS_SUCCESS)
                    {
                        CloseHandle(io);
                        CloseHandle(ctl);
                        return null;
                    }

                    int inLen = caps.InputReportByteLength;
                    int outLen = caps.OutputReportByteLength;
                    int featLen = caps.FeatureReportByteLength;

                    bool canRead = io != IntPtr.Zero && inLen > 0;
                    bool canWrite = io != IntPtr.Zero && outLen > 0;
                    bool canFeature = (io != IntPtr.Zero || ctl != IntPtr.Zero) && featLen > 0;

                    // 只读句柄专供 Feature：读写句柄在独占集合上根本打不开
                    if (!canFeature) { CloseHandle(ctl); ctl = IntPtr.Zero; }

                    return new HidSession(iface, inLen, outLen, featLen, io, ctl, canRead, canWrite, canFeature);
                }
                finally { HidD_FreePreparsedData(preparsed); }
            }

            // ── 控制写 / 中断写 ───────────────────────────────────
            /// <summary>output report 走控制管道（HidD_SetOutputReport）。</summary>
            public bool WriteControl(ReadOnlySpan<byte> frame)
            {
                if (!CanWrite) return false;
                byte[] buf = Rent(frame);
                try
                {
                    fixed (byte* p = buf)
                        return HidD_SetOutputReport(_io, p, (uint)Math.Min(buf.Length, OutputLen));
                }
                finally { }
            }

            /// <summary>中断写：多数厂商接收器只认这一条（WriteFile）。</summary>
            public bool WriteInterrupt(ReadOnlySpan<byte> frame)
            {
                if (WriteInterruptOnly(frame)) return true;
                // 部分复合设备的中断写通道被上层占用，退回控制写再试一次
                return WriteControl(frame);
            }

            /// <summary>
            /// 只走中断写，不做控制写回退。少数设备把「控制写」当成复位/握手信号，
            /// 多写一帧就会被踢出当前状态，只能严格单通道。
            /// </summary>
            public bool WriteInterruptOnly(ReadOnlySpan<byte> frame)
            {
                if (!CanWrite) return false;
                byte[] buf = Rent(frame);
                fixed (byte* p = buf)
                    return WriteOverlapped(_io, p, (uint)Math.Min(buf.Length, OutputLen), 120);
            }

            // ── 中断读 ───────────────────────────────────────────
            public int ReadInput(byte[] buffer, int timeoutMs)
            {
                if (!CanRead) return -1;
                int len = Math.Min(buffer.Length, InputLen);
                if (len <= 0) return -1;
                fixed (byte* p = buffer)
                {
                    if (!ReadOverlapped(_io, p, (uint)len, timeoutMs, out uint read)) return -1;
                    return (int)read;
                }
            }

            /// <summary>把积压的输入报文读干净，避免把上一轮的应答当成这一轮的。</summary>
            public void Drain(int quietMs = 8, int maxFrames = 12)
            {
                if (!CanRead) return;
                var scratch = new byte[Math.Max(InputLen, 1)];
                for (int i = 0; i < maxFrames; i++)
                    if (ReadInput(scratch, quietMs) <= 0) return;
            }

            /// <summary>发一帧再读一帧应答；返回读到的字节数，-1 表示超时/失败。</summary>
            public int Exchange(ReadOnlySpan<byte> request, byte[] response, int timeoutMs, bool interrupt)
            {
                bool sent = interrupt ? WriteInterrupt(request) : WriteControl(request);
                if (!sent) return -1;
                return ReadInput(response, timeoutMs);
            }

            // ── Feature ──────────────────────────────────────────
            public bool GetFeature(byte reportId, Span<byte> buffer)
            {
                if (!CanFeature) return false;
                IntPtr h = _ctl != IntPtr.Zero ? _ctl : _io;
                int len = Math.Max(FeatureLen, 1);
                byte[] buf = new byte[len + FeatureGuard];
                buf[0] = reportId;
                fixed (byte* p = buf)
                {
                    if (!HidD_GetFeature(h, p, (uint)len) &&
                        !HidD_GetFeature(h, p, (uint)(len + 1)))
                        return false;
                }
                int copy = Math.Min(buffer.Length, len);
                buf.AsSpan(0, copy).CopyTo(buffer);
                return true;
            }

            /// <summary>
            /// 主动取一帧 input report（HidD_GetInputReport）。少数设备（雷柏 V+ / HyperX /
            /// Alienware）的应答只在这条同步通路上取得到，普通 ReadFile 永远是空的。
            /// </summary>
            public int GetInputReport(byte reportId, Span<byte> buffer)
            {
                if (!CanRead) return -1;
                IntPtr h = _io != IntPtr.Zero ? _io : _ctl;
                if (h == IntPtr.Zero) return -1;

                int len = Math.Max(InputLen, 1);
                byte[] buf = new byte[len + FeatureGuard];
                buf[0] = reportId;
                fixed (byte* p = buf)
                {
                    if (!HidD_GetInputReport(h, p, (uint)len) &&
                        !HidD_GetInputReport(h, p, (uint)(len + 1)))
                        return -1;
                }
                int copy = Math.Min(buffer.Length, len);
                buf.AsSpan(0, copy).CopyTo(buffer);
                return copy;
            }

            public bool SetFeature(ReadOnlySpan<byte> frame)            {
                if (!CanFeature) return false;
                IntPtr h = _ctl != IntPtr.Zero ? _ctl : _io;
                int len = Math.Max(FeatureLen, frame.Length);
                byte[] buf = new byte[len + FeatureGuard];
                frame.CopyTo(buf);
                fixed (byte* p = buf)
                    return HidD_SetFeature(h, p, (uint)len) || HidD_SetFeature(h, p, (uint)(len + 1));
            }

            private static byte[] Rent(ReadOnlySpan<byte> frame)
            {
                // 帧长由调用方按 caps 准备好；这里只保证不会越界
                var buf = new byte[Math.Max(frame.Length, 1)];
                frame.CopyTo(buf);
                return buf;
            }

            public void Dispose()
            {
                if (_io != IntPtr.Zero) { CloseHandle(_io); _io = IntPtr.Zero; }
                if (_ctl != IntPtr.Zero) { CloseHandle(_ctl); _ctl = IntPtr.Zero; }
            }
        }
    }
}
