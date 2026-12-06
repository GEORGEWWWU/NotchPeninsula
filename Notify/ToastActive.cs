// =============================================================================
//  ToastActive.cs —— 单文件、自包含、无 Main、无命令行
//  namespace ToastActivatorProbe
//  公开面只有两个：ToastActive.Active(...) / active(...) 与 ActiveCodes（码表）
//  其余全部 internal；只读系统数据，不改注册表 / 快捷方式 / 通知库，不联网。
// =============================================================================
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace ToastActivatorProbe;


// =============================================================================
//  PUBLIC 1/2：返回码表（数值与「返回码表.txt」一一对应）
//  约定：>=0 成功，低 8 位 = 最终执行结果所归属的手段，高位 = 警告标志；<0 失败。
//  只有 ToastActive.ResolveFinalCode() 会产出 int，过程里不产生任何返回码。
// =============================================================================
public static class ActiveCodes
{
    public const int STAGE_AUMID       = 0;
    public const int STAGE_COM         = 1;
    public const int STAGE_SHELLEXEC   = 2;
    public const int STAGE_FOCUS       = 3;
    public const int STAGE_WPN_LAUNCH  = 4;
    public const int STAGE_UIA         = 5;
    public const int STAGE_IPC         = 6;
    public const int STAGE_DIRECT_EXE  = 7;
    public const int STAGE_PHYSICAL    = 8;
    public const int STAGE_APPSFOLDER  = 9;
    public const int STAGE_RAW_EXE     = 10;
    public const int OK_DRYRUN         = 20;

    public const int FLAG_COLDSTART    = 0x100;
    public const int FLAG_APPROX       = 0x200;
    public const int FLAG_MULTI        = 0x400;

    public const int ERR_NO_TARGET           = -1;
    public const int ERR_BAD_ARGS            = -2;
    public const int ERR_NOTIFICATION_ACCESS = -3;
    public const int ERR_UNRESOLVED_TARGET   = -4;   // 目标线索在系统里解析不到，已禁止盲选/裸启动
    public const int ERR_ALL_FAILED          = -10;
    public const int ERR_DRYRUN_NO_ACTION    = -11;
    public const int ERR_GATED               = -12;
    public const int ERR_EXCEPTION           = int.MinValue;

    private static readonly Dictionary<int, string> Map = new()
    {
        [STAGE_AUMID]      = "最终：通过 AUMID（AAM，携带通知上下文时传 launch）唤醒成功",
        [STAGE_COM]        = "最终：通过 COM 激活器（CLSID → INotificationActivationCallback::Activate）唤醒成功",
        [STAGE_SHELLEXEC]  = "最终：通过 ShellExecute 唤醒成功（3a 协议/CLSID 反查、3b 数据库单条带上下文 launch、3c 目标 exe 或快捷方式）",
        [STAGE_FOCUS]      = "最终：聚焦已存在的同名窗口成功（没有新开窗口）",
        [STAGE_WPN_LAUNCH] = "最终：WPN launch + AssocQueryString 协议 handler 唤醒成功",
        [STAGE_UIA]        = "最终：UIA InvokePattern 点击通知唤醒成功",
        [STAGE_IPC]        = "最终：WM_COPYDATA 转发给已运行实例成功",
        [STAGE_DIRECT_EXE] = "最终：直传 launch 参数给目标 exe 成功",
        [STAGE_PHYSICAL]   = "最终：物理鼠标点击通知唤醒成功",
        [STAGE_APPSFOLDER] = "最终：explorer.exe shell:AppsFolder\\<AUMID> 唤醒成功",
        [STAGE_RAW_EXE]    = "最终：裸启动 exe / App Paths 兜底成功",
        [OK_DRYRUN]        = "最终：只读诊断完成，已确认可用路径，未真正激活",
        [ERR_NO_TARGET]           = "最终：未提供任何目标线索",
        [ERR_BAD_ARGS]            = "最终：参数非法",
        [ERR_NOTIFICATION_ACCESS] = "最终：通知访问不足且定位信息不够",
        [ERR_UNRESOLVED_TARGET]   = "最终：目标线索在系统中解析不到（通知中心/AppsFolder/注册表/快捷方式均未命中，且无通知文本或 launch）；已禁止从 WPN 库盲选与任何裸启动，未激活任何程序",
        [ERR_ALL_FAILED]          = "最终：所有已执行阶段均未成功（真不行）",
        [ERR_DRYRUN_NO_ACTION]    = "最终：只读模式且无可用路径",
        [ERR_GATED]               = "最终：被激活次数闸门拦截",
        [ERR_EXCEPTION]           = "最终：未捕获异常，见 ToastActive.LastException"
    };

    public static bool IsSuccess(int code) => code >= 0;
    public static int StageOf(int code) => code < 0 ? -1 : (code & 0xFF);

    public static string Describe(int code)
    {
        if (code < 0)
            return Map.TryGetValue(code, out string? f) ? f : $"未知失败码 {code}";
        int stage = code & 0xFF, flags = code & ~0xFF;
        string s = Map.TryGetValue(stage, out string? m) ? m : $"未知最终阶段 {stage}";
        var extra = new List<string>();
        if ((flags & FLAG_COLDSTART) != 0) extra.Add("冷启动（此前无同名进程）");
        if ((flags & FLAG_APPROX) != 0)   extra.Add("WPN 近似匹配");
        if ((flags & FLAG_MULTI) != 0)    extra.Add("多次激活");
        return extra.Count == 0 ? s : s + "；附加：" + string.Join("、", extra);
    }
}

internal enum FinalKind
{
    Success, DryRun, DryRunNoAction, NoTarget, BadArgs,
    NoNotificationAccess, UnresolvedTarget, Gated, AllFailed, Exception
}


// =============================================================================
//  INTERNAL：日志（默认不落盘；写出前统一脱敏，避免泄露通知正文/会话参数/用户目录）
// =============================================================================
internal sealed class Logger : IDisposable
{
    private readonly TextWriter _writer;
    private readonly object _gate = new();
    public string Path { get; }

    public Logger(bool writeFile, string prefix = "universal_log_")
    {
        Path = $"{prefix}{DateTime.Now:yyyyMMdd_HHmmss}.txt";
        _writer = writeFile
            ? new StreamWriter(Path, false, new UTF8Encoding(false)) { AutoFlush = true }
            : TextWriter.Null;
    }

    public void Line(string level, string message)
    {
        string line = Sanitize($"[{DateTime.Now:HH:mm:ss.fff}] [{level,-4}] {message}");
        lock (_gate) _writer.WriteLine(line);
    }
    public void Step(int n, string title)
    {
        Line("INFO", "");
        Line("INFO", $"---------------- 阶段 {n} : {title} ----------------");
    }
    public void Kv(string key, object? value) => Line("INFO", $"    {key,-40}: {value ?? "<无>"}");
    public void Info(string m) => Line("INFO", m);
    public void Ok(string m) => Line("OK  ", m);
    public void Warn(string m) => Line("WARN", m);
    public void Fail(string m) => Line("FAIL", m);

    /// <summary>脱敏：URL 只保留 scheme 与长度；本机用户目录替换为占位符。</summary>
    private static string Sanitize(string s)
    {
        s = Regex.Replace(s,
            @"\b([a-z][a-z0-9+.\-]*)://[^\s;，；|""')\]]+",
            m => m.Groups[1].Value + "://<已脱敏 len=" + m.Value.Length + ">",
            RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"[A-Za-z]:\\Users\\[^\\\s]+", "<用户目录>", RegexOptions.IgnoreCase);
        return s;
    }

    public void Dispose()
    { lock (_gate) { _writer.Flush(); if (!ReferenceEquals(_writer, TextWriter.Null)) _writer.Dispose(); } }
}


// =============================================================================
//  INTERNAL：WPN 通知库只读定位（严格校验 + 文本打分 + 只取最符合的一条）
//  只读快照到临时目录，finally 删除；不写库、不删通知、不遍历执行历史 launch。
// =============================================================================
internal static class Wpn
{
    internal sealed class LocateResult
    {
        public string? Launch;
        public string? SelectedXml;
        public int Score = -1;            // 身份分（文本命中词数 × 20）
        public int FormatScore = -1;     // 格式分：仅用于同分排序，不能构成「选中」依据
        public int MatchedParts;
        public int TotalParts;
        public int RawCount;
        public int ValidCount;
        public List<string> AllLaunches = new();
        public string Status = "not_run";
    }

    internal static LocateResult Locate(string? aumid, string? toastText, Logger log)
    {
        var res = new LocateResult { Status = "start" };
        string? tmp = null;
        try
        {
            string baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Notifications");
            string db = Path.Combine(baseDir, "wpndatabase.db");
            if (!File.Exists(db)) { res.Status = "not_found"; return res; }

            tmp = Path.Combine(Path.GetTempPath(),
                "tap_wpn_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            foreach (var f in new[] { "wpndatabase.db", "wpndatabase.db-wal", "wpndatabase.db-shm" })
            {
                string src = Path.Combine(baseDir, f);
                if (File.Exists(src))
                {
                    try { File.Copy(src, Path.Combine(tmp, f), true); }
                    catch { /* 被占用时退回读原文件 */ }
                }
            }

            var xmls = new List<string>();
            foreach (var f in Directory.GetFiles(tmp, "wpndatabase.db*"))
            {
                try { xmls.AddRange(ExtractToastXmls(Encoding.UTF8.GetString(File.ReadAllBytes(f)))); }
                catch { }
            }
            res.RawCount = xmls.Count;

            var valid = xmls.Where(IsValidToastXml).ToList();
            res.ValidCount = valid.Count;
            if (valid.Count == 0) { res.Status = "no_valid_xml"; return res; }

            foreach (var x in valid)
            {
                var m = Regex.Match(x, @"(?i)<toast\b[^>]*\blaunch\s*=\s*[""']([^""']*)[""']");
                if (m.Success && IsLaunchUrl(m.Groups[1].Value)
                    && !res.AllLaunches.Contains(m.Groups[1].Value, StringComparer.OrdinalIgnoreCase))
                    res.AllLaunches.Add(m.Groups[1].Value);
            }

            // ★ 身份校验（v7.3 修复）：必须有「通知文本词命中」才允许认定某条 XML
            //   就是调用方选中的那条通知。格式分（protocol +8 / 根 launch +5 / AUMID +2）
            //   只用于同分排序，绝不能独立构成选中依据 —— 否则库中带协议激活的
            //   历史通知（如 ntqq-notification://）会在无文本线索时稳居第一被误执行。
            var ranked = valid.Select(x => new { Xml = x, S = ScoreXml(x, toastText, aumid) })
                              .OrderByDescending(v => v.S.Total).ToList();
            var best = ranked[0];
            res.Score = best.S.Identity;
            res.FormatScore = best.S.Format;
            res.MatchedParts = best.S.MatchedParts;
            res.TotalParts = best.S.TotalParts;

            if (best.S.Identity < MinIdentityScore)
            {
                res.Status = "no_identity_match";
                res.SelectedXml = null;
                res.Launch = null;   // ★ 关键：绝不返回任何 launch
                return res;
            }
            res.SelectedXml = best.Xml;

            var ml = Regex.Match(best.Xml,
                @"(?i)<toast\b[^>]*\blaunch\s*=\s*[""']([^""']*)[""']");
            if (!ml.Success) { res.Status = "no_launch"; return res; }
            if (!IsLaunchUrl(ml.Groups[1].Value)) { res.Status = "bad_launch"; return res; }
            res.Launch = ml.Groups[1].Value;
            res.Status = "located";
        }
        catch (Exception ex) { res.Status = "error:" + ex.GetType().Name; }
        finally
        {
            if (tmp != null)
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }
        return res;
    }

    private static bool IsValidToastXml(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > 20000) return false;
        if (!xml.StartsWith("<toast ", StringComparison.OrdinalIgnoreCase)
            && !xml.StartsWith("<toast>", StringComparison.OrdinalIgnoreCase)) return false;
        if (!xml.TrimEnd().EndsWith("</toast>", StringComparison.OrdinalIgnoreCase)) return false;
        if (xml.IndexOf("<visual", StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (xml.IndexOf("<binding", StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (xml.IndexOf("<text", StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (!Regex.IsMatch(xml, @"(?i)<text[^>]*>[^<]*</text>")) return false;
        if (xml.Any(ch => ch < 0x20 && ch != '\r' && ch != '\n')) return false;
        if (xml.IndexOf("<toast2", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (xml.IndexOf("<toast(", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        return true;
    }

    private static bool IsLaunchUrl(string s)
        => !string.IsNullOrWhiteSpace(s) && s.Length < 4096
           && Regex.IsMatch(s, @"^[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase);

    /// <summary>至少命中一个通知文本词才允许「选中」；20 分 = 一个词。</summary>
    private const int MinIdentityScore = 20;

    private sealed class XmlScore
    {
        public int Identity;       // 文本命中词数 × 20 —— 唯一的选中依据
        public int Format;         // 格式分 —— 仅排序，不能选中
        public int MatchedParts;
        public int TotalParts;
        public int Total => Identity * 100 + Format;
    }

    private static XmlScore ScoreXml(string xml, string? toastText, string? aumid)
    {
        var r = new XmlScore();
        if (!string.IsNullOrWhiteSpace(toastText))
            foreach (var part in toastText!.Split(new[] { '|', ' ', '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string p = part.Trim();
                if (p.Length < 2) continue;
                r.TotalParts++;
                if (xml.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    r.Identity += 20;
                    r.MatchedParts++;
                }
            }
        // 以下三项都是「格式分」：只影响同身份分时的排序，不构成选中依据
        if (xml.IndexOf("activationType=\"protocol\"", StringComparison.OrdinalIgnoreCase) >= 0) r.Format += 8;
        if (Regex.IsMatch(xml, @"(?i)<toast\b[^>]*\blaunch\s*=")) r.Format += 5;
        if (!string.IsNullOrWhiteSpace(aumid)
            && xml.IndexOf(aumid!, StringComparison.OrdinalIgnoreCase) >= 0) r.Format += 2;
        return r;
    }

    private static List<string> ExtractToastXmls(string blob)
    {
        var res = new List<string>();
        try
        {
            foreach (Match m in Regex.Matches(blob,
                         @"<toast\b[^>]*>.*?</toast>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
                res.Add(m.Value);
        }
        catch { }
        return res;
    }
}


// =============================================================================
//  INTERNAL：通用激活链（无 Main、无命令行、不对外暴露）
// =============================================================================
internal sealed class UniversalRequest
{
    public string? Aumid;
    public string? AppName;
    public string? ToastText;
    public string? Launch;
    public string? Protocol;
    public string? TargetExe;

    public int MaxActivations = 1;      // 成功即停，避免重复唤起 / 多开
    public bool DryRun;                 // 只诊断，不激活
    public bool UiClick = true;         // UIA Invoke 兜底
    public bool PhysicalClick;          // 物理鼠标点击（默认关，会动鼠标）
    public bool DirectExe = true;       // 直传 exe / 裸启动 exe 兜底
    public bool UseWpnDatabase = true;
    public bool AllowAllLaunches;       // 默认关：绝不遍历未读列表
    public bool WriteLog = true;
}

internal sealed class UniversalAttempt
{
    public int Stage;
    public string Name = "";
    public bool ProbeOnly;
    public bool ApiOk;
    public bool Observed;
    public bool Success;
    public bool IsBareLaunch;      // 只开了新窗口 / 裸启动，没携带通知上下文
    public bool UsedLaunch;        // 用的是选中通知那条带上下文的 launch
    public string Evidence = "";
}

internal sealed class UniversalResult
{
    public FinalKind Kind = FinalKind.AllFailed;
    public int WinnerStage = -1;
    public int ActivationCount;
    public bool ColdStart;
    public bool Approx;
    public bool DryRun;
    public string? TargetExe;
    public string? Launch;
    public string? WpnStatus;
    public int WpnScore = -1;
    public int CandidateClsids;
    public int MatchingShortcuts;
    public int ProtocolCandidates;
    public bool HasContextualLaunch;
    public bool UsedContextualLaunch;
    public readonly List<UniversalAttempt> Attempts = new();
}

/// <summary>
/// 任意程序的严格 fallback 链：
///   ① AUMID 唤醒  →  ② COM 唤醒  →  ③ ShellExecute  →  ④ Focus 同名窗口
///   ③ 内部：3a 协议scheme(CLSID→COM反查) → 3b 数据库单条launch → 3c 目标exe/.lnk
///   → ⑤ WPN/协议 handler  →  ⑥ UIA  →  ⑦ WM_COPYDATA  →  ⑧ 直传 exe
///   → ⑨ 物理点击  →  ⑩ AppsFolder  →  ⑪ 裸启动 exe
/// 严格按顺序执行；当前阶段成功立即停止，后续阶段一律不再执行（启动只用一次，不跑完整条链）。
/// 所有阶段跑完仍无成功 → 才返回「真不行」。
/// </summary>
internal static class UniversalActivator
{
    /// <summary>③-3a：HKCU/HKLM\Software\Classes\CLSID 里 LocalServer32 指向目标 exe 的命中项。</summary>
    private sealed class ClsidHit
    {
        public string Clsid = "";
        public string Command = "";
        public string Source = "";
    }

    /// <summary>枚举 HKCU / HKLM 的 CLSID，找 LocalServer32 等默认值指向目标 exe 的激活器（任意程序通用）。</summary>
    private static List<ClsidHit> EnumerateClsidPointingToExe(string? exeLeaf)
    {
        var res = new List<ClsidHit>();
        if (string.IsNullOrWhiteSpace(exeLeaf)) return res;
        var hives = new (RegistryKey Key, string Name)[]
        {
            (Registry.CurrentUser, "HKCU"),
            (Registry.LocalMachine, "HKLM")
        };
        foreach (var rel in new[] { @"Software\Classes\CLSID", @"Volatile Software\Classes\CLSID" })
            foreach (var h in hives)
            {
                RegistryKey? k = null;
                try { k = h.Key.OpenSubKey(rel); } catch { }
                if (k == null) continue;
                foreach (var sub in SafeNames(k))
                {
                    RegistryKey? one = null;
                    try { one = k.OpenSubKey(sub); } catch { continue; }
                    if (one == null) continue;
                    foreach (var v in new[] { "LocalServer32", "LocalServer", "CommandLine", "InprocServer32" })
                    {
                        string? cmd = null;
                        try { cmd = one.OpenSubKey(v)?.GetValue(null) as string; } catch { }
                        if (!string.IsNullOrWhiteSpace(cmd)
                            && cmd!.IndexOf(exeLeaf!, StringComparison.OrdinalIgnoreCase) >= 0
                            && !res.Any(x => x.Clsid == sub))
                        {
                            res.Add(new ClsidHit
                            {
                                Clsid = sub,
                                Command = cmd!,
                                Source = string.Join("\\", h.Name, rel, sub, v)
                            });
                        }
                    }
                    try { one.Close(); } catch { }
                }
                try { k.Close(); } catch { }
            }
        return res;
    }

    private sealed class Ctx
    {
        public UniversalRequest Req = new();
        public Logger Log = null!;
        public string? Aumid;
        public string? AppName;
        public string? ToastText;
        public string? Launch;
        public string? TargetExe;
        public string? ProcName;
        public string? ExeLeaf;

        public List<ShortcutInfo> Shortcuts = new();
        public List<AppFolderEntry> AppsFolder = new();
        public List<RegAumidEntry> RegAumids = new();
        public List<string> CandidateClsids = new();
        public List<ClsidHit> ExeClsidHits = new();   // ③-3a 用：LocalServer32 指向目标 exe 的 CLSID
        public List<string> Protocols = new();
        public List<string> ShellCandidates = new();   // 供阶段③ ShellExecute 的 URL/路径
        public bool SelectorResolved;                  // 目标线索是否在系统里解析到（决定是否允许裸启动）
        public bool AllowBareFallback = true;         // false = 禁止一切无上下文的启动/盲选
        public bool HasContextualLaunch;               // 是否拿到选中通知那条带上下文的 launch
        public string? ContextualLaunch;
        public Wpn.LocateResult Wpn = new();
        public List<string> Keys = new();              // 观察新进程/窗口时的匹配关键字

        public bool HasAnyPath => Launch != null || TargetExe != null
                                  || Shortcuts.Count > 0 || AppsFolder.Count > 0
                                  || CandidateClsids.Count > 0 || Protocols.Count > 0
                                  || !string.IsNullOrWhiteSpace(Aumid)
                                  || !string.IsNullOrWhiteSpace(AppName);
    }

    private sealed class Snap
    {
        public Dictionary<uint, string> Procs = new();   // pid -> 进程名（小写）
        public List<Native.WinInfo> Wins = new();
        public HashSet<IntPtr> Hwnds = new();
        public IntPtr Fore;

        public static Snap Take()
        {
            var s = new Snap();
            try
            {
                foreach (var p in Process.GetProcesses())
                    try { s.Procs[(uint)p.Id] = (p.ProcessName ?? "").ToLowerInvariant(); } catch { }
            }
            catch { }
            try
            {
                s.Wins = Native.EnumerateWindows();
                s.Hwnds = new HashSet<IntPtr>(s.Wins.Select(w => w.Hwnd));
            }
            catch { }
            try { s.Fore = Native.GetForegroundWindow(); } catch { }
            return s;
        }
    }

    // =====================================================================
    //  入口
    // =====================================================================
    public static UniversalResult Run(UniversalRequest req, Logger log)
    {
        var result = new UniversalResult { DryRun = req.DryRun };
        var ctx = BuildContext(req, log, result);

        log.Step(20, "通用激活链 —— 任意程序，严格按 AUMID → COM → ShellExecute → Focus → 兜底 顺序");
        log.Line("INFO", "    严格按顺序：当前阶段成功就立即停止，后续阶段一律不再执行（启动只一次，不跑完整条链）。");
        log.Line("INFO", "    ③ 内部再分 3a 协议 scheme://（含 CLSID→COM 反查）→ 3b 数据库单条 launch → 3c 目标 exe/快捷方式。");
        log.Line("INFO", "    不假设任何具体应用：AUMID / 应用名 / 通知文本 / launch / exe 全部来自调用方或系统查询。");
        log.Kv("AUMID", ctx.Aumid ?? "<空>");
        log.Kv("应用名", ctx.AppName ?? "<空>");
        log.Kv("通知文本", ctx.ToastText ?? "<空>");
        log.Kv("解析到的目标 exe", ctx.TargetExe ?? "<无>");
        log.Kv("进程匹配关键字", string.Join(" , ", ctx.Keys));
        log.Kv("匹配快捷方式数", ctx.Shortcuts.Count);
        log.Kv("候选 COM CLSID 数", ctx.CandidateClsids.Count);
        log.Kv("协议候选数", ctx.Protocols.Count);
        log.Kv("WPN 定位状态", ctx.Wpn.Status);
        log.Kv("WPN 身份分（文本命中）", ctx.Wpn.Score);
        log.Kv("DryRun", req.DryRun);
        log.Kv("MaxActivations", req.MaxActivations);
        log.Kv("是否解析到有效目标线索", ctx.SelectorResolved);
        log.Kv("是否允许无上下文裸启动", ctx.AllowBareFallback);
        log.Kv("是否拿到选中通知的带上下文 launch", ctx.HasContextualLaunch);
        log.Kv("带上下文 launch", ctx.ContextualLaunch ?? "<无>");
        log.Kv("WPN 身份分 / 命中词数", $"{ctx.Wpn.Score} / {ctx.Wpn.MatchedParts} of {ctx.Wpn.TotalParts}");
        log.Kv("WPN 格式分（仅排序，不作选中依据）", ctx.Wpn.FormatScore);
        log.Line("INFO", "    ★ 判定口径：只有「带通知上下文的 launch / COM Activate / 真冷启动 / 前台变为目标」算激活；");
        log.Line("INFO", "      「仅新弹出一个窗口、无新进程、前台未变」不算激活，继续往下走（避免把新开窗口当成已唤醒）。");

        var stages = new (int Stage, string Name, Func<Ctx, bool, UniversalAttempt> Fn)[]
        {
            (ActiveCodes.STAGE_AUMID,       "① AUMID 唤醒（AAM / 匹配 .lnk / shell:AppsFolder）", TryAumid),
            (ActiveCodes.STAGE_COM,         "② COM 唤醒（CustomActivator / CLSID → Activate）",  TryCom),
            (ActiveCodes.STAGE_SHELLEXEC,   "③ ShellExecute：3a 协议scheme(CLSID→COM) → 3b 单条launch → 3c exe/.lnk", TryShellExecute),
            (ActiveCodes.STAGE_FOCUS,       "④ Focus 存在的、相同名字的窗口",                  TryFocus),
            (ActiveCodes.STAGE_WPN_LAUNCH,  "⑤ WPN launch + AssocQueryString 协议 handler",     TryWpnAndAssoc),
            (ActiveCodes.STAGE_UIA,         "⑥ UIA InvokePattern 点击通知",                     TryUia),
            (ActiveCodes.STAGE_IPC,         "⑦ WM_COPYDATA 转发给已运行实例",                   TryIpc),
            (ActiveCodes.STAGE_DIRECT_EXE,  "⑧ 直传 launch 给目标 exe",                        TryDirectExe),
            (ActiveCodes.STAGE_PHYSICAL,    "⑨ 物理鼠标点击通知",                              TryPhysical),
            (ActiveCodes.STAGE_APPSFOLDER,  "⑩ explorer.exe shell:AppsFolder\\<AUMID>",        TryAppsFolder),
            (ActiveCodes.STAGE_RAW_EXE,     "⑪ 裸启动 exe / App Paths 兜底",                    TryRawExe)
        };

        bool activated = false;
        int winner = -1;
        int executed = 0;

        foreach (var st in stages)
        {
            Snap before = Snap.Take();
            bool readOnly = req.DryRun;           // 只有 dryRun 是只读；不再有「成功后继续只读探测」
            UniversalAttempt att;
            try { att = st.Fn(ctx, readOnly); }
            catch (Exception ex)
            {
                att = new UniversalAttempt { Evidence = "阶段异常: " + ex.GetType().Name + ": " + ex.Message };
            }
            att.Stage = st.Stage;
            att.Name = st.Name;
            att.ProbeOnly = readOnly;
            executed++;

            System.Threading.Thread.Sleep(220);   // 给系统一点时间起进程 / 建窗口
            Snap after = Snap.Take();
            var obs = Observe(before, after, ctx);
            att.Observed = obs.Any || obs.OnlyNewWindow;
            if (!string.IsNullOrEmpty(obs.Evidence))
                att.Evidence += (att.Evidence.Length > 0 ? "；" : "") + obs.Evidence;

            // ★ 仅「又弹了一个新窗口」且本阶段 API 也没真正激活 → 不算成功，继续下一阶段
            if (obs.OnlyNewWindow && !att.ApiOk && !obs.Any)
            {
                att.IsBareLaunch = true;
                att.Evidence += "；[降级] 仅新开窗口，未携带通知上下文，不作为激活成功，继续往下执行";
            }

            if (!readOnly && (att.ApiOk || obs.Any))
            {
                att.Success = true;
                activated = true;
                winner = st.Stage;
                result.ActivationCount = 1;       // 启动只用一次
                result.ColdStart = obs.Cold;
                result.UsedContextualLaunch = att.UsedLaunch;
            }
            result.Attempts.Add(att);

            string state = att.Success ? "成功" : (readOnly ? "只读探测" : "未成功");
            log.Line(att.Success ? "OK  " : "INFO",
                     $"    阶段 {st.Stage,2} [{state,-6}] {st.Name}  apiOk={att.ApiOk} observed={att.Observed}");
            if (!string.IsNullOrWhiteSpace(att.Evidence))
                log.Line("INFO", "           证据: " + att.Evidence);

            if (activated) break;                 // ★ 成功即停，后续阶段一律不再执行
        }

        // 补记「未执行」阶段：日志里仍能看到完整顺序，但明确标注是成功即停跳过
        for (int i = executed; i < stages.Length; i++)
        {
            result.Attempts.Add(new UniversalAttempt
            {
                Stage = stages[i].Stage,
                Name = stages[i].Name,
                ProbeOnly = true,
                Evidence = "未执行：前面的阶段已成功唤醒，按「成功即停」不再向下执行（启动只一次）"
            });
            log.Line("INFO",
                     $"    阶段 {stages[i].Stage,2} [跳过  ] {stages[i].Name} —— 成功即停，未执行");
        }

        result.WinnerStage = winner;
        result.TargetExe = ctx.TargetExe;
        result.Launch = ctx.Launch ?? ctx.Wpn.Launch;
        result.WpnStatus = ctx.Wpn.Status;
        result.WpnScore = ctx.Wpn.Score;
        result.CandidateClsids = ctx.CandidateClsids.Count;
        result.MatchingShortcuts = ctx.Shortcuts.Count;
        result.ProtocolCandidates = ctx.Protocols.Count;
        result.Approx = ctx.Wpn.Status == "located"
                        && ctx.Wpn.TotalParts > 0
                        && ctx.Wpn.MatchedParts < ctx.Wpn.TotalParts;

        // 本层只记录「最终执行结果类别」，不产生任何 int 返回码。
        result.Kind = req.DryRun
            ? (ctx.SelectorResolved ? FinalKind.DryRun : FinalKind.DryRunNoAction)
            : activated ? FinalKind.Success
            : !ctx.SelectorResolved ? FinalKind.UnresolvedTarget   // ★ 无效线索：明确拒绝盲选
            : FinalKind.AllFailed;
        log.Kv("最终执行结果类别", result.Kind.ToString());
        log.Line(activated ? "OK  " : "WARN",
                 activated ? "最终执行结果：已唤醒目标程序（返回码由调用层统一按码表解析）"
                           : "最终执行结果：所有已执行阶段均未成功（返回码由调用层统一按码表解析）");
        return result;
    }

    // =====================================================================
    //  只读上下文：解析目标 exe / 快捷方式 / CLSID / 协议 / WPN launch
    // =====================================================================
    private static Ctx BuildContext(UniversalRequest req, Logger log, UniversalResult result)
    {
        var c = new Ctx
        {
            Req = req,
            Aumid = NullIf(req.Aumid),
            AppName = NullIf(req.AppName),
            ToastText = NullIf(req.ToastText),
            Launch = NullIf(req.Launch) ?? NullIf(req.Protocol),
            TargetExe = NullIf(req.TargetExe),
            Log = log
        };

        // ① 通知中心补文本（只给 AUMID/应用名时）
        if (string.IsNullOrWhiteSpace(c.ToastText) && string.IsNullOrWhiteSpace(c.Launch))
        {
            try
            {
                string? filled = ToastActive.FillFromNotificationCenterAsync(c.Aumid, c.AppName)
                                            .GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(filled))
                {
                    c.ToastText = filled;
                    log.Ok($"从通知中心补出选中通知文本: {filled}");
                }
            }
            catch (Exception ex) { log.Warn("通知中心补文本失败: " + ex.GetType().Name); }
        }

        // ② 开始菜单快捷方式（按 AUMID / 应用名匹配）
        try
        {
            var all = Native.ScanStartMenu(log, out _);
            c.Shortcuts = all.Where(s =>
                    (!string.IsNullOrWhiteSpace(c.Aumid)
                     && string.Equals(s.Aumid, c.Aumid, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(c.AppName)
                        && s.Path.IndexOf(c.AppName!, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();
            foreach (var s in c.Shortcuts)
            {
                if (string.IsNullOrWhiteSpace(c.TargetExe) && !string.IsNullOrWhiteSpace(s.TargetExe))
                    c.TargetExe = s.TargetExe;
                if (!string.IsNullOrWhiteSpace(s.ActivatorClsid))
                    AddClsid(c, s.ActivatorClsid);
            }
        }
        catch (Exception ex) { log.Warn("快捷方式扫描失败: " + ex.Message); }

        // ③ AppsFolder
        try
        {
            var apps = Native.EnumerateAppsFolder(log);
            c.AppsFolder = apps.Where(a =>
                    (!string.IsNullOrWhiteSpace(c.Aumid)
                     && string.Equals(a.Aumid, c.Aumid, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(c.AppName)
                        && (a.Name ?? "").IndexOf(c.AppName!, StringComparison.OrdinalIgnoreCase) >= 0))
                .ToList();
            foreach (var a in c.AppsFolder)
                if (!string.IsNullOrWhiteSpace(a.ActivatorClsid)) AddClsid(c, a.ActivatorClsid);
        }
        catch (Exception ex) { log.Warn("AppsFolder 枚举失败: " + ex.Message); }

        // ④ 注册表 AUMID 清单 / CustomActivator（HKCU + HKLM + HKCR）
        try
        {
            c.RegAumids = Native.EnumerateRegAumids(log)
                .Where(x => !string.IsNullOrWhiteSpace(c.Aumid)
                            && string.Equals(x.Aumid, c.Aumid, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var x in c.RegAumids)
                if (!string.IsNullOrWhiteSpace(x.CustomActivator)) AddClsid(c, x.CustomActivator);
            if (!string.IsNullOrWhiteSpace(c.Aumid))
                foreach (var kv in Native.LookupCustomActivator(c.Aumid!))
                    if (!string.IsNullOrWhiteSpace(kv.Value)) AddClsid(c, kv.Value);
        }
        catch (Exception ex) { log.Warn("注册表 AUMID 枚举失败: " + ex.Message); }

        // ⑤ 进程名 / exe leaf
        if (!string.IsNullOrWhiteSpace(c.TargetExe))
        {
            try
            {
                c.ExeLeaf = Path.GetFileName(c.TargetExe);
                c.ProcName = Path.GetFileNameWithoutExtension(c.TargetExe);
            }
            catch { }
        }
        if (string.IsNullOrWhiteSpace(c.ProcName) && !string.IsNullOrWhiteSpace(c.AppName))
            c.ProcName = c.AppName!.Trim();

        // ⑥ HKCU/HKLM CLSID 反查（通用：LocalServer32 指向目标 exe）
        //    只读预热：结果同时供 ② COM 唤醒 与 ③-3a「协议 scheme://」复用。
        if (!string.IsNullOrWhiteSpace(c.ExeLeaf))
        {
            c.ExeClsidHits = EnumerateClsidPointingToExe(c.ExeLeaf);
            foreach (var hit in c.ExeClsidHits) AddClsid(c, hit.Clsid);
            log.Kv("HKCU/HKLM CLSID 反查命中（LocalServer32→目标 exe）", c.ExeClsidHits.Count);
        }

        // ⑦ 协议反查 + AssocQueryString 补 exe
        if (!string.IsNullOrWhiteSpace(c.TargetExe))
        {
            foreach (var p in Native.FindProtocolsForExe(c.TargetExe))
                if (!c.Protocols.Contains(p, StringComparer.OrdinalIgnoreCase)) c.Protocols.Add(p);

            foreach (var p in c.Protocols)
            {
                string scheme = p.EndsWith("://") ? p.Substring(0, p.Length - 3) : p;
                string? exe = Native.AssocQuery(Native.ASSOCSTR_EXECUTABLE, scheme);
                if (!string.IsNullOrWhiteSpace(exe) && string.IsNullOrWhiteSpace(c.TargetExe))
                    c.TargetExe = Native.ExtractExe(exe) ?? exe;
            }
        }

        // ⑧ 目标线索有效性判定（v7.3 核心修复）
        //    只有「解析到了真实目标」才允许从 WPN 库选中一条、或做任何裸启动。
        //    否则（例如只传了一个资源字符串当 AUMID，通知中心/AppsFolder/注册表全不命中）
        //    绝不让 Wpn.Locate 去库里盲选 —— 那会选中库中分数最高的历史协议通知并误激活。
        c.SelectorResolved =
               !string.IsNullOrWhiteSpace(c.ToastText)
            || !string.IsNullOrWhiteSpace(c.Launch)
            || !string.IsNullOrWhiteSpace(c.TargetExe)
            || c.Shortcuts.Count > 0
            || c.AppsFolder.Count > 0
            || c.RegAumids.Count > 0
            || !string.IsNullOrWhiteSpace(c.AppName);
        c.AllowBareFallback = c.SelectorResolved;
        log.Kv("目标线索解析到的依据",
            $"文本={(!string.IsNullOrWhiteSpace(c.ToastText) ? "有" : "无")} "
          + $"显式launch={(!string.IsNullOrWhiteSpace(c.Launch) ? "有" : "无")} "
          + $"exe={(!string.IsNullOrWhiteSpace(c.TargetExe) ? "有" : "无")} "
          + $"快捷方式={c.Shortcuts.Count} AppsFolder={c.AppsFolder.Count} "
          + $"注册表AUMID={c.RegAumids.Count} 应用名={(!string.IsNullOrWhiteSpace(c.AppName) ? "有" : "无")}");

        // ⑧' WPN 库唯一定位（纯只读，不激活；身份校验不过就绝不返回 launch）
        if (!c.SelectorResolved)
        {
            c.Wpn.Status = "no_selector";
            log.Warn("目标线索在系统中解析不到 → 跳过 WPN 扫描、禁止盲选与所有裸启动，"
                   + "避免误激活通知库里的其它应用（例如只给无效 AUMID 时弹出 QQ）。");
        }
        else if (req.UseWpnDatabase)
        {
            c.Wpn = Wpn.Locate(c.Aumid, c.ToastText, log);
            log.Kv("WPN 原始片段 / 有效 XML", $"{c.Wpn.RawCount} / {c.Wpn.ValidCount}");
            log.Kv("WPN 库中合法 launch 数（默认不遍历）", c.Wpn.AllLaunches.Count);
            log.Kv("WPN 身份分 / 命中词数", $"{c.Wpn.Score} / {c.Wpn.MatchedParts} of {c.Wpn.TotalParts}");
            log.Kv("WPN 格式分（仅排序）", c.Wpn.FormatScore);
            log.Kv("WPN 定位状态", c.Wpn.Status);
            log.Kv("WPN 选中 launch", c.Wpn.Launch ?? "<无>");
            if (c.Wpn.Status == "no_identity_match")
                log.Warn("WPN 库中没有任何一条 XML 命中通知文本 → 拒绝把「库里分数最高的那条」"
                       + "当作选中通知，不返回 launch。");
        }
        else c.Wpn.Status = "not_run";

        // ⑨ 汇总 ShellExecute 候选（去重，绝不把全部历史 launch 塞进来）
        if (!string.IsNullOrWhiteSpace(c.Launch)) c.ShellCandidates.Add(c.Launch!);
        if (!string.IsNullOrWhiteSpace(c.Wpn.Launch)
            && !c.ShellCandidates.Contains(c.Wpn.Launch!, StringComparer.OrdinalIgnoreCase))
            c.ShellCandidates.Add(c.Wpn.Launch!);
        foreach (var p in c.Protocols) c.ShellCandidates.Add(p);
        if (req.AllowAllLaunches)
            foreach (var u in c.Wpn.AllLaunches)
                if (!c.ShellCandidates.Contains(u, StringComparer.OrdinalIgnoreCase)) c.ShellCandidates.Add(u);
        if (!string.IsNullOrWhiteSpace(c.TargetExe)) c.ShellCandidates.Add(c.TargetExe!);
        foreach (var s in c.Shortcuts) c.ShellCandidates.Add(s.Path);

        // ⑩ 观察用关键字
        foreach (var k in new[] { c.Aumid, c.AppName, c.ProcName, c.ExeLeaf,
                                  Path.GetFileNameWithoutExtension(c.TargetExe ?? ""),
                                  FirstWord(c.ToastText) })
        {
            string? v = NullIf(k);
            if (v == null || v.Length < 2) continue;
            if (v.Equals("Windows", StringComparison.OrdinalIgnoreCase)) continue;
            if (!c.Keys.Contains(v, StringComparer.OrdinalIgnoreCase)) c.Keys.Add(v);
        }

        // ⑪「带通知上下文的 launch」= WPN 按 toastText 打分选中的那一条根 launch
        //    （优先）或调用方显式给的 launch；两者都不是「猜」出来的裸 scheme://。
        string? contextual = c.Wpn.Launch ?? c.Launch;
        if (!string.IsNullOrWhiteSpace(contextual)
            && contextual!.Length < 4096
            && Regex.IsMatch(contextual, @"^[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase))
        {
            c.HasContextualLaunch = true;
            c.ContextualLaunch = contextual;
        }
        log.Kv("是否拿到选中通知的带上下文 launch", c.HasContextualLaunch);
        log.Kv("带上下文 launch 来源", c.Wpn.Launch != null
            ? $"WPN 数据库最符合的一条（相关度={c.Wpn.Score}）"
            : (c.Launch != null ? "调用方显式指定" : "<无>"));
        log.Kv("带上下文 launch", c.ContextualLaunch ?? "<无>");

        result.HasContextualLaunch = c.HasContextualLaunch;
        result.TargetExe = c.TargetExe;
        result.Launch = c.Launch ?? c.Wpn.Launch;
        return c;
    }

    private static void AddClsid(Ctx c, string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return;
        string v = s!.Trim().Trim('{', '}');
        if (!c.CandidateClsids.Contains(v, StringComparer.OrdinalIgnoreCase))
            c.CandidateClsids.Add(v);
    }

    private static IEnumerable<string> SafeNames(RegistryKey k)
    {
        try { return k.GetSubKeyNames(); } catch { return Array.Empty<string>(); }
    }

    private static string? NullIf(string? s) => string.IsNullOrWhiteSpace(s) ? null : s!.Trim();

    private static string? FirstWord(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return s!.Split(new[] { '|', ' ', '\r', '\n', ':', ';' }, StringSplitOptions.RemoveEmptyEntries)
                 .FirstOrDefault();
    }

    private static bool IsTarget(Native.WinInfo w, Ctx c)
        => c.Keys.Any(k => k.Length >= 2 &&
             (w.ProcessName.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0
              || w.Title.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0
              || w.ClassName.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0
              || w.ExePath.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0));

    /// <summary>目标进程是否已经在运行（用于避免「已在跑还去裸启动弹新窗口」）。</summary>
    private static bool TargetProcessRunning(Ctx c)
    {
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                string n = p.ProcessName ?? "";
                if (c.Keys.Any(k => k.Length >= 2
                                    && n.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static (bool Any, bool OnlyNewWindow, string Evidence, bool Cold) Observe(Snap b, Snap a, Ctx c)
    {
        var ev = new List<string>();
        bool cold = false;
        bool realActivation = false;   // 新进程 / 冷启动 / 前台变为目标窗口
        bool newWindowSeen = false;

        int CountTarget(Dictionary<uint, string> d)
            => d.Values.Count(v => c.Keys.Any(k => v.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0));

        int bT = CountTarget(b.Procs), aT = CountTarget(a.Procs);
        var newTargetPids = a.Procs.Keys
            .Where(k => !b.Procs.ContainsKey(k)
                        && c.Keys.Any(x => a.Procs[k].IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0))
            .ToList();
        if (newTargetPids.Count > 0)
        {
            ev.Add("新目标进程 PID=" + string.Join(",", newTargetPids.Take(5)));
            realActivation = true;
        }
        if (bT == 0 && aT > 0) { cold = true; realActivation = true; ev.Add("冷启动（此前无同名进程）"); }

        var newTargetWins = a.Wins
            .Where(w => !b.Hwnds.Contains(w.Hwnd) && IsTarget(w, c)).ToList();
        if (newTargetWins.Count > 0)
        {
            newWindowSeen = true;
            ev.Add($"新目标窗口 {newTargetWins.Count} 个: " +
                   string.Join(" / ", newTargetWins.Take(2).Select(w => w.Title)));
        }

        if (a.Fore != b.Fore && a.Fore != IntPtr.Zero
            && a.Wins.Any(w => w.Hwnd == a.Fore && IsTarget(w, c)))
        {
            realActivation = true;
            ev.Add("前台窗口变为目标窗口");
        }

        // ★ 仅有新窗口、没有新进程、前台也没变成目标 → 是「又弹了一个窗口」，不是激活
        bool onlyNewWindow = newWindowSeen && !realActivation;
        if (onlyNewWindow)
            ev.Add("判定：仅新开窗口（无新进程、前台未变），不作为「激活成功」");

        return (realActivation, onlyNewWindow, string.Join("；", ev), cold);
    }

    private static UniversalAttempt Probe(string what)
        => new() { Evidence = "只读模式（dryRun），不执行激活：" + what };

    private static UniversalAttempt Ok(string evidence)
        => new() { ApiOk = true, Evidence = evidence };

    private static UniversalAttempt No(string evidence)
        => new() { Evidence = evidence };

    /// <summary>裸启动 / 无通知上下文：本身不算激活；只有观察到新进程或前台变为目标时才算。</summary>
    private static UniversalAttempt Bare(string evidence)
        => new()
        {
            IsBareLaunch = true,
            Evidence = evidence + "；[裸启动] 未携带通知上下文，仅当观察到新进程 / 前台变为目标窗口时才算激活"
        };

    private static IntPtr Shell(string file, string? args = null)
        => Native.ShellExecuteW(IntPtr.Zero, "open", file, args, null, 5 /* SW_SHOW */);

    // =====================================================================
    //  ① AUMID 唤醒
    // =====================================================================
    private static UniversalAttempt TryAumid(Ctx c, bool readOnly)
    {
        if (string.IsNullOrWhiteSpace(c.Aumid))
            return No("没有 AUMID，跳过（可改用 appName / toastText / launch）");

        var ev = new List<string>
        {
            $"[①] AUMID={c.Aumid}；匹配快捷方式 {c.Shortcuts.Count} 个，AppsFolder 命中 {c.AppsFolder.Count} 个",
            "[①] 本阶段只做 AAM（打包应用的官方激活）；.lnk / shell:AppsFolder 的裸启动已归位到 ③-3c / ⑩，"
            + "避免抢先弹出一个不带通知上下文的新窗口、再被误判成「已激活」"
        };
        if (c.HasContextualLaunch)
            ev.Add("[①] ★ 已拿到选中通知的带上下文 launch → 本阶段不做任何裸启动，交给 ③-3b 执行那唯一一次激活");
        if (readOnly) return Probe(string.Join("；", ev));

        // IApplicationActivationManager::ActivateApplication —— 打包应用的 AUMID 唤醒
        // 若拿到了 launch，把它作为 arguments 传给应用，保证「带上下文」而不是空启动。
        try
        {
            Guid cls = Native.CLSID_ApplicationActivationManager;
            Guid iid = Native.IID_IApplicationActivationManager;
            int hr = Native.CoCreateInstance(ref cls, IntPtr.Zero, Native.CLSCTX_ALL, ref iid, out IntPtr p);
            if (hr == 0 && p != IntPtr.Zero)
            {
                try
                {
                    var aam = (IApplicationActivationManager)
                        Marshal.GetTypedObjectForIUnknown(p, typeof(IApplicationActivationManager));
                    string args = c.ContextualLaunch ?? "";
                    int hrAct = aam.ActivateApplication(c.Aumid!, args, 0, out uint pid);
                    ev.Add($"AAM ActivateApplication(aumid={c.Aumid}, args={(args.Length > 0 ? "<带上下文 launch>" : "<空>")}) "
                         + $"hr=0x{hrAct:X8} pid={pid}");
                    if (hrAct == 0)
                        return new UniversalAttempt
                        {
                            ApiOk = true,
                            UsedLaunch = !string.IsNullOrEmpty(args),
                            Evidence = "[①] AAM 激活成功｜" + string.Join("；", ev)
                        };
                }
                finally { Marshal.Release(p); }
            }
            else ev.Add($"AAM CoCreateInstance hr=0x{hr:X8}");
        }
        catch (Exception ex) { ev.Add("AAM 异常: " + ex.GetType().Name); }

        ev.Add("AUMID 非打包应用（或 AAM 不适用）→ 继续 ② COM 唤醒，不做裸启动");
        return No("[①] AUMID 唤醒未成功（不做裸启动）｜" + string.Join("；", ev));
    }

    // =====================================================================
    //  ② COM 唤醒
    // =====================================================================
    private static UniversalAttempt TryCom(Ctx c, bool readOnly)
    {
        if (c.CandidateClsids.Count == 0)
            return No("没有候选 CLSID（CustomActivator / ToastActivatorCLSID / CLSID 反查均为空）");
        if (readOnly) return Probe("候选 CLSID: " + string.Join(" , ", c.CandidateClsids));

        var ev = new List<string>();
        bool ok = false;
        Guid iid = Native.IID_INotificationActivationCallback;
        foreach (var raw in c.CandidateClsids)
        {
            if (!Guid.TryParse(raw, out Guid g)) continue;
            foreach (uint ctxFlag in new[] { Native.CLSCTX_LOCAL_SERVER, Native.CLSCTX_ALL })
            {
                uint f = ctxFlag;
                int hr = Native.CoCreateInstance(ref g, IntPtr.Zero, f, ref iid, out IntPtr p);
                ev.Add($"CoCreateInstance({raw}, ctx=0x{f:X}) hr=0x{hr:X8}");
                if (hr == 0 && p != IntPtr.Zero)
                {
                    try
                    {
                        var cb = (INotificationActivationCallback)
                            Marshal.GetTypedObjectForIUnknown(p, typeof(INotificationActivationCallback));
                        int hrAct = cb.Activate(c.Aumid ?? "", null, IntPtr.Zero, 0);
                        ev.Add($"  Activate({c.Aumid}) hr=0x{hrAct:X8}");
                        if (hrAct >= 0) ok = true;
                    }
                    catch (Exception ex) { ev.Add("  Activate 异常: " + ex.GetType().Name); }
                    finally { Marshal.Release(p); }
                }
                else if (p != IntPtr.Zero) Marshal.Release(p);
                if (ok) break;
            }
            if (ok) break;
        }
        return ok ? Ok(string.Join("；", ev)) : No(string.Join("；", ev));
    }

    // =====================================================================
    //  ③ ShellExecute —— 严格三子步骤，任一成功即返回（不再向下）
    //   3a 协议 scheme:// ：先查数据库 → 枚举 HKCU/HKLM\Software\Classes\CLSID
    //                       用 LocalServer32 指向目标 exe 反查激活器 → 命中就
    //                       CoCreateInstance → INotificationActivationCallback::Activate；
    //                       不行才按原方案尝试协议激活（AssocQueryString + ShellExecute）
    //   3b launch URL     ：只从数据库取「最符合的那一条」根 launch，不猜不构造，仅执行一条
    //   3c 目标 exe/快捷方式：ShellExecute 目标 exe，再试匹配 AUMID 的 .lnk
    // =====================================================================
    private static UniversalAttempt TryShellExecute(Ctx c, bool readOnly)
    {
        if (readOnly)
        {
            var pa = Step3a_ProtocolScheme(c, true);
            var pb = Step3b_WpnLaunchUrl(c, true);
            var pc = Step3c_TargetExeOrShortcut(c, true);
            return new UniversalAttempt
            {
                ProbeOnly = true,
                Evidence = "③只读候选｜" + pa.Evidence + "｜" + pb.Evidence + "｜" + pc.Evidence
            };
        }

        var a = Step3a_ProtocolScheme(c, false);
        if (a.ApiOk) return a;                    // 3a 成功 → 立即返回，不再执行 3b/3c
        var b = Step3b_WpnLaunchUrl(c, false);
        if (b.ApiOk) return b;                    // 3b 成功 → 立即返回，不再执行 3c
        var d = Step3c_TargetExeOrShortcut(c, false);
        if (d.ApiOk) return d;
        return No("③三个子步骤均未成功｜" + a.Evidence + "｜" + b.Evidence + "｜" + d.Evidence);
    }

    /// <summary>3a：协议 scheme:// —— 先查数据库，再 CLSID 反查 COM 激活器，不行才按原方案协议激活。</summary>
    private static UniversalAttempt Step3a_ProtocolScheme(Ctx c, bool readOnly)
    {
        var ev = new List<string>();

        // 3a-1 先查数据库（WPN 只读定位，纯上下文，不激活）
        ev.Add($"[3a-1] 查 WPN 数据库: status={c.Wpn.Status} 原始片段={c.Wpn.RawCount} "
             + $"有效XML={c.Wpn.ValidCount} 选中相关度={c.Wpn.Score} 库中launch数={c.Wpn.AllLaunches.Count}");

        // 3a-2 枚举 HKCU/HKLM\Software\Classes\CLSID，LocalServer32 指向目标 exe
        var hits = c.ExeClsidHits.Count > 0
            ? c.ExeClsidHits
            : EnumerateClsidPointingToExe(c.ExeLeaf);
        ev.Add($"[3a-2] 枚举 HKCU/HKLM\\Software\\Classes\\CLSID，LocalServer32 指向 "
             + $"{c.ExeLeaf ?? "<无目标 exe>"} → 命中 {hits.Count} 项");
        foreach (var h in hits.Take(8)) ev.Add($"      {h.Source} = {h.Command}");

        if (readOnly) return Probe(string.Join("；", ev));

        // 3a-3 命中就 CoCreateInstance → Activate
        Guid iid = Native.IID_INotificationActivationCallback;
        bool ok = false;
        foreach (var h in hits)
        {
            if (!Guid.TryParse(h.Clsid, out Guid g)) continue;
            foreach (uint ctxFlag in new[] { Native.CLSCTX_LOCAL_SERVER, Native.CLSCTX_ALL })
            {
                uint f = ctxFlag;
                int hr = Native.CoCreateInstance(ref g, IntPtr.Zero, f, ref iid, out IntPtr pCb);
                ev.Add($"      CoCreateInstance({h.Clsid}, ctx=0x{f:X}) hr=0x{hr:X8}");
                if (hr == 0 && pCb != IntPtr.Zero)
                {
                    try
                    {
                        var cb = (INotificationActivationCallback)
                            Marshal.GetTypedObjectForIUnknown(pCb, typeof(INotificationActivationCallback));
                        int hrAct = cb.Activate(c.Aumid ?? "", null, IntPtr.Zero, 0);
                        ev.Add($"      Activate({c.Aumid}) hr=0x{hrAct:X8}");
                        if (hrAct >= 0) ok = true;
                    }
                    catch (Exception ex) { ev.Add("      Activate 异常: " + ex.GetType().Name); }
                    finally { Marshal.Release(pCb); }
                }
                else if (pCb != IntPtr.Zero) Marshal.Release(pCb);
                if (ok) break;
            }
            if (ok) break;
        }
        if (ok) return Ok("[3a] CLSID 反查的 COM 激活器 Activate 成功｜" + string.Join("；", ev));

        // 3a-4 不行 → 按原方案尝试协议激活（只用真实已注册 scheme，绝不猜/拼 probe）
        ev.Add("[3a-4] COM 激活器未命中或失败，按原方案尝试协议激活 "
             + "(AssocQueryString 验证 handler；只用真实反查到的 scheme://，不构造猜测 URL)");
        if (c.Protocols.Count == 0)
            ev.Add("      没有反查到任何已注册 URL 协议（不猜测）");
        foreach (var p in c.Protocols.Take(8))
        {
            string scheme = p.EndsWith("://") ? p.Substring(0, p.Length - 3) : p;
            string? cmd = Native.AssocQuery(Native.ASSOCSTR_COMMAND, scheme);
            string? exe = Native.AssocQuery(Native.ASSOCSTR_EXECUTABLE, scheme);
            ev.Add($"      {scheme} COMMAND={cmd ?? "<无>"} EXECUTABLE={exe ?? "<无>"}");
        }

        bool running = TargetProcessRunning(c);
        if (c.HasContextualLaunch || running)
        {
            // ★ 关键：裸 scheme:// 不带 peerUid / 会话参数，执行它只会再弹一个空窗口，
            //   然后被误判为「激活成功」，把真正带上下文的 ③-3b 挡在后面（v7 的退化点）。
            string why = c.HasContextualLaunch
                ? "已拿到选中通知的带上下文 launch → 让位给 ③-3b 用那条完整 launch 激活一次"
                : "目标进程已在运行、又没有带上下文的 launch → 裸协议只会再弹一个空窗口，交给 ④ Focus 同名窗口";
            ev.Add("[3a-4] ★ " + why + "；本子步骤只做 handler 诊断，不执行裸 scheme://");
            return No("[3a] 协议 scheme:// 仅诊断，未激活｜" + string.Join("；", ev));
        }

        // 没有带上下文的 launch 时，才真的执行裸 scheme 协议激活（作为兜底）
        if (!c.AllowBareFallback)
        {
            ev.Add("[3a-4] 目标线索未解析到 → 禁止执行任何裸 scheme://（避免误激活无关应用）");
            return No("[3a] 协议 scheme:// 仅诊断，未激活（禁止裸启动）｜" + string.Join("；", ev));
        }
        foreach (var p in c.Protocols.Take(8))
        {
            IntPtr r = Shell(p);
            ev.Add($"      ShellExecute({p}) = {(long)r}");
            if (r.ToInt64() > 32) { ok = true; break; }
        }
        return ok
            ? Bare("[3a] 裸协议已启动（未携带通知上下文）｜" + string.Join("；", ev))
            : No("[3a] 协议 scheme:// 路径失败｜" + string.Join("；", ev));
    }

    /// <summary>3b：只从数据库拿「最符合的那一条」launch，不猜不构造，仅执行一条 ShellExecute。</summary>
    private static UniversalAttempt Step3b_WpnLaunchUrl(Ctx c, bool readOnly)
    {
        // 来源优先级：WPN 数据库【身份校验通过】的那一条根 launch；
        // 数据库没定位到时，才用调用方显式给的 launch（那是确定值，不是猜）。
        if (c.Wpn.Launch != null && c.Wpn.Status != "located")
            return No("[3b] WPN 未通过身份校验（状态=" + c.Wpn.Status + "）→ 拒绝使用该 launch，不猜测");
        string? url = c.Wpn.Launch ?? c.Launch;
        string source = c.Wpn.Launch != null
            ? $"WPN 身份校验通过的一条（身份分={c.Wpn.Score}，命中 {c.Wpn.MatchedParts}/{c.Wpn.TotalParts} 个文本词）"
            : (c.Launch != null ? "调用方显式指定（非猜测）" : "<无>");

        if (string.IsNullOrWhiteSpace(url))
            return No("[3b] 数据库中未定位到 launch，且调用方也没给；不猜测、不构造、不遍历历史通知");
        if (url!.Length >= 4096 || !Regex.IsMatch(url, @"^[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase))
            return No("[3b] 该 launch 不是合法 scheme:// URL，拒绝执行（乱码保护）");

        string note = $"[3b] 来源={source}；launch={url}；仅执行这一条（不构造 probe、不遍历库里其它通知）";
        if (readOnly) return Probe(note);

        IntPtr r = Shell(url);
        string evidence = note + $"；ShellExecute = {(long)r}";
        return r.ToInt64() > 32
            ? new UniversalAttempt
              {
                  ApiOk = true,
                  UsedLaunch = true,
                  Evidence = "[3b] 带上下文的 launch 激活成功（等同 Windows 点击该通知）｜" + evidence
              }
            : No("[3b] launch URL 未成功｜" + evidence);
    }

    /// <summary>3c：目标 exe / 匹配 AUMID 的快捷方式，成功即停。</summary>
    private static UniversalAttempt Step3c_TargetExeOrShortcut(Ctx c, bool readOnly)
    {
        var ev = new List<string> { "[3c] 目标 exe / 快捷方式（不猜测 URL）" };
        if (!c.AllowBareFallback)
            return No("[3c] 目标线索未解析到 → 禁止裸启动 exe / 快捷方式（避免误激活无关应用）");
        if (!c.HasContextualLaunch && TargetProcessRunning(c))
            return No("[3c] 目标进程已在运行、且没有带上下文的 launch → 裸启动只会再弹一个新窗口，"
                    + "跳过，交给 ④ Focus 同名窗口 / ⑤ WPN handler（这正是 v7「新开窗口」的根因）");
        bool hasExe = !string.IsNullOrWhiteSpace(c.TargetExe) && File.Exists(c.TargetExe!);
        if (!hasExe) ev.Add($"      目标 exe 不可用: {c.TargetExe ?? "<无>"}");
        if (!hasExe && c.Shortcuts.Count == 0) return No(string.Join("；", ev) + "；无可执行目标");
        if (readOnly)
        {
            ev.Add($"      只读候选 exe={c.TargetExe ?? "<无>"} .lnk数={c.Shortcuts.Count}");
            return Probe(string.Join("；", ev));
        }

        bool ok = false;
        if (hasExe)
        {
            IntPtr r = Shell(c.TargetExe!);
            ev.Add($"      ShellExecute({c.TargetExe}) = {(long)r}");
            if (r.ToInt64() > 32) ok = true;
        }
        if (!ok)
        {
            foreach (var s in c.Shortcuts.Take(6))
            {
                IntPtr r = Shell(s.Path);
                ev.Add($"      ShellExecute(.lnk {s.Path}) = {(long)r}");
                if (r.ToInt64() > 32) { ok = true; break; }
            }
        }
        return ok ? Bare("[3c] 目标 exe/快捷方式已启动｜" + string.Join("；", ev))
                  : No("[3c] 目标 exe/快捷方式未成功｜" + string.Join("；", ev));
    }

    // =====================================================================
    //  ④ Focus 同名窗口
    // =====================================================================
    private static UniversalAttempt TryFocus(Ctx c, bool readOnly)
    {
        List<Native.WinInfo> wins;
        try { wins = Native.EnumerateWindows(); }
        catch (Exception ex) { return No("窗口枚举失败: " + ex.Message); }

        var cand = wins.Where(w => IsTarget(w, c))
                       .OrderByDescending(w => w.Visible)
                       .ThenByDescending(w => w.Title.Length)
                       .ToList();

        // 再按窗口上的 System.AppUserModel.ID 精确补一批
        if (!string.IsNullOrWhiteSpace(c.Aumid))
        {
            try
            {
                foreach (var m in Native.FindWindowsForAumid(c.Aumid!, c.Log))
                    if (!cand.Any(w => w.Hwnd == m.Hwnd))
                        cand.Add(new Native.WinInfo
                        {
                            Hwnd = m.Hwnd, Pid = m.Pid, ProcessName = m.ProcessName,
                            Title = m.Title, Visible = m.Visible, Iconic = m.Iconic
                        });
            }
            catch { }
        }

        if (cand.Count == 0)
            return No($"没有匹配关键字 {string.Join("/", c.Keys)} 的顶层窗口");
        if (readOnly) return Probe($"匹配窗口 {cand.Count} 个: " +
                                    string.Join(" / ", cand.Take(3).Select(w => w.Title)));

        var ev = new List<string>();
        bool ok = false;
        foreach (var w in cand.Take(10))
        {
            bool f = Native.Focus(w.Hwnd);
            ev.Add($"Focus(0x{w.Hwnd.ToInt64():X} {w.ProcessName} [{w.Title}]) = {f}");
            if (f) { ok = true; break; }
        }
        return ok ? Ok(string.Join("；", ev)) : No(string.Join("；", ev));
    }

    // =====================================================================
    //  ⑤ WPN launch + AssocQueryString 协议 handler
    // =====================================================================
    private static UniversalAttempt TryWpnAndAssoc(Ctx c, bool readOnly)
    {
        var ev = new List<string>();
        // ★ 只认「身份校验通过的 WPN launch」或「调用方显式给的 launch」；
        //   绝不回退到 ShellCandidates.FirstOrDefault()（那可能是协议/路径，会误激活别的应用）
        if (c.Wpn.Launch != null && c.Wpn.Status != "located")
            return No("⑤ WPN 未通过身份校验（状态=" + c.Wpn.Status + "）→ 拒绝使用，不猜测");
        string? url = c.Wpn.Launch ?? c.Launch;
        if (url == null) return No("⑤ 没有身份校验通过的 launch，也没有调用方显式给的 launch；不猜测、不回退候选");

        string scheme = url.IndexOf(':') > 0 ? url.Substring(0, url.IndexOf(':')).ToLowerInvariant() : "";
        string? cmd = scheme.Length > 0 ? Native.AssocQuery(Native.ASSOCSTR_COMMAND, scheme) : null;
        string? exe = scheme.Length > 0 ? Native.AssocQuery(Native.ASSOCSTR_EXECUTABLE, scheme) : null;
        ev.Add($"AssocQuery({scheme}) COMMAND={cmd ?? "<无>"} EXECUTABLE={exe ?? "<无>"}");

        if (readOnly) return Probe("WPN launch=" + url + "；" + string.Join("；", ev));

        bool ok = false;
        if (!string.IsNullOrWhiteSpace(cmd))
        {
            string? real = Native.ExtractExe(cmd!) ?? exe;
            if (!string.IsNullOrWhiteSpace(real) && File.Exists(real!))
            {
                IntPtr r = Shell(real!, "\"" + url + "\"");
                ev.Add($"ShellExecute(handler exe, launch) = {(long)r}");
                if (r.ToInt64() > 32) ok = true;
            }
        }
        if (!ok)
        {
            IntPtr r2 = Shell(url);
            ev.Add($"ShellExecute(WPN launch) = {(long)r2}");
            if (r2.ToInt64() > 32) ok = true;
        }
        return ok
            ? new UniversalAttempt
              {
                  ApiOk = true,
                  UsedLaunch = c.Wpn.Launch != null || c.Launch != null,
                  Evidence = "[⑤] WPN launch / 协议 handler 激活成功｜" + string.Join("；", ev)
              }
            : No("[⑤] WPN launch / 协议 handler 未成功｜" + string.Join("；", ev));
    }

    // =====================================================================
    //  ⑥ UIA InvokePattern
    // =====================================================================
    private static UniversalAttempt TryUia(Ctx c, bool readOnly)
    {
        if (!c.AllowBareFallback)
            return No("⑥ 目标线索未解析到 → 禁止 UIA 点击（无法确定该点哪一条通知）");
        if (!c.Req.UiClick) return No("UIA 已由调用方关闭");
        object? el = FindUiaElement(c);
        if (el == null) return No("UIA 未找到通知元素（通知中心收起 / 列表虚拟化）");
        if (readOnly) return Probe("UIA 已找到通知元素");

        try
        {
            var pt = Type.GetType("System.Windows.Automation.InvokePattern, UIAutomationClient");
            if (pt != null)
            {
                var pat = el.GetType().GetMethod("GetCurrentPattern")?.Invoke(el, new[] { pt });
                if (pat != null)
                {
                    pat.GetType().GetMethod("Invoke")?.Invoke(pat, null);
                    return Ok("UIA InvokePattern.Invoke() 已调用");
                }
                return No("元素不支持 InvokePattern");
            }
        }
        catch (Exception ex) { return No("InvokePattern 不可用: " + ex.Message); }
        return No("InvokePattern 类型不可用");
    }

    private static object? FindUiaElement(Ctx c)
    {
        try
        {
            var uia = Type.GetType("System.Windows.Automation.AutomationElement, UIAutomationClient");
            if (uia == null) return null;
            object? root = uia.GetProperty("RootElement", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (root == null) return null;
            var pc = Type.GetType("System.Windows.Automation.PropertyCondition, UIAutomationClient");
            var ctor = pc?.GetConstructors().FirstOrDefault(x =>
                x.GetParameters().Length == 2 && x.GetParameters()[1].ParameterType == typeof(object));
            var nameProp = uia.GetField("NameProperty")?.GetValue(null);
            if (ctor == null || nameProp == null) return null;
            var tTree = Type.GetType("System.Windows.Automation.TreeScope, UIAutomationClient");
            if (tTree == null) return null;
            object descendants = Enum.ToObject(tTree, 2);

            foreach (string key in new[] { c.AppName, c.ToastText, c.Aumid }
                         .Where(x => !string.IsNullOrWhiteSpace(x))!)
            {
                object cond = ctor.Invoke(new[] { nameProp, (object)key! });
                var m = root.GetType().GetMethod("FindFirst", new[] { tTree, cond.GetType() });
                object? found = m?.Invoke(root, new[] { descendants, cond });
                if (found != null) return found;
            }
        }
        catch { }
        return null;
    }

    // =====================================================================
    //  ⑦ WM_COPYDATA
    // =====================================================================
    private static UniversalAttempt TryIpc(Ctx c, bool readOnly)
    {
        if (!c.AllowBareFallback)
            return No("⑦ 目标线索未解析到 → 禁止 WM_COPYDATA 投递（避免发给无关进程）");
        string? url = c.Launch ?? c.Wpn.Launch ?? c.Aumid ?? c.AppName;
        if (url == null) return No("没有可投递的内容");
        var procs = new List<Process>();
        if (!string.IsNullOrWhiteSpace(c.ProcName))
        {
            try { procs.AddRange(Process.GetProcessesByName(c.ProcName!)); } catch { }
        }
        if (procs.Count == 0 && !string.IsNullOrWhiteSpace(c.AppName))
        {
            try { procs.AddRange(Process.GetProcessesByName(c.AppName!)); } catch { }
        }
        var withWindow = procs.Where(p =>
        {
            try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; }
        }).ToList();
        if (withWindow.Count == 0) return No("没有带主窗口的同名运行实例");
        if (readOnly) return Probe($"可投递实例 {withWindow.Count} 个");

        int sent = 0;
        foreach (var p in withWindow)
        {
            try
            {
                var (ok, _) = Native.SendUrl(p.MainWindowHandle, url);
                if (ok) sent++;
            }
            catch { }
        }
        return sent > 0 ? Ok($"WM_COPYDATA 投递给 {sent} 个实例") : No("WM_COPYDATA 未确认投递");
    }

    // =====================================================================
    //  ⑧ 直传 launch 给 exe
    // =====================================================================
    private static UniversalAttempt TryDirectExe(Ctx c, bool readOnly)
    {
        if (!c.Req.DirectExe) return No("直传 exe 已由调用方关闭");
        if (!c.AllowBareFallback)
            return No("⑧ 目标线索未解析到 → 禁止直传/启动 exe（避免误激活无关应用）");
        if (string.IsNullOrWhiteSpace(c.TargetExe) || !File.Exists(c.TargetExe!))
            return No("没有可启动的目标 exe");
        string? url = c.Launch ?? c.Wpn.Launch;
        if (readOnly) return Probe($"目标 exe={c.TargetExe}  launch={url ?? "<无>"}");

        try
        {
            var psi = new ProcessStartInfo(c.TargetExe!)
            {
                Arguments = string.IsNullOrWhiteSpace(url) ? "" : "\"" + url + "\"",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(c.TargetExe!) ?? ""
            };
            var p = Process.Start(psi);
            return p != null ? Ok($"Process.Start({c.TargetExe}) pid={p.Id}") : No("Process.Start 返回 null");
        }
        catch (Exception ex) { return No("直传 exe 失败: " + ex.Message); }
    }

    // =====================================================================
    //  ⑨ 物理鼠标点击
    // =====================================================================
    private static UniversalAttempt TryPhysical(Ctx c, bool readOnly)
    {
        if (!c.Req.PhysicalClick) return No("物理点击已由调用方关闭（默认关，避免动鼠标）");
        object? el = FindUiaElement(c);
        if (el == null) return No("UIA 未找到通知元素，无法取坐标");
        var uia = Type.GetType("System.Windows.Automation.AutomationElement, UIAutomationClient");
        var brProp = uia?.GetField("BoundingRectangleProperty")?.GetValue(null);
        if (brProp == null) return No("BoundingRectangleProperty 不可用");
        var getVal = el.GetType().GetMethods().FirstOrDefault(m =>
            m.Name == "GetCurrentPropertyValue" && m.GetParameters().Length == 1);
        object? rect = getVal?.Invoke(el, new[] { brProp });
        if (rect == null) return No("取不到 BoundingRectangle");
        double x = D(rect, "X"), y = D(rect, "Y"), w = D(rect, "Width"), h = D(rect, "Height");
        if (w <= 0 || h <= 0) return No("矩形为空，跳过");
        int cx = (int)(x + w / 2), cy = (int)(y + h / 2);
        if (readOnly) return Probe($"可点击坐标 ({cx},{cy})");
        Native.PhysicalClick(cx, cy);
        return Ok($"已在 ({cx},{cy}) 发送物理鼠标左键点击");
    }

    private static double D(object o, string prop)
    {
        try { return Convert.ToDouble(o.GetType().GetProperty(prop)?.GetValue(o) ?? 0d); }
        catch { return 0d; }
    }

    // =====================================================================
    //  ⑩ explorer.exe shell:AppsFolder\<AUMID>
    // =====================================================================
    private static UniversalAttempt TryAppsFolder(Ctx c, bool readOnly)
    {
        if (string.IsNullOrWhiteSpace(c.Aumid)) return No("没有 AUMID");
        if (!c.AllowBareFallback)
            return No("⑩ 目标线索未解析到 → 禁止 explorer.exe shell:AppsFolder 裸启动（避免打开无关项）");
        string arg = "shell:AppsFolder\\" + c.Aumid;
        if (readOnly) return Probe("explorer.exe " + arg);
        try
        {
            var p = Process.Start(new ProcessStartInfo("explorer.exe")
            {
                Arguments = arg, UseShellExecute = true
            });
            return p != null ? Bare($"explorer.exe {arg} pid={p.Id}") : No("explorer.exe 返回 null");
        }
        catch (Exception ex) { return No("AppsFolder 启动失败: " + ex.Message); }
    }

    // =====================================================================
    //  ⑪ 裸启动 exe / App Paths 兜底
    // =====================================================================
    private static UniversalAttempt TryRawExe(Ctx c, bool readOnly)
    {
        var ev = new List<string>();
        if (readOnly) return Probe($"exe={c.TargetExe ?? "<无>"} appName={c.AppName ?? "<无>"}");
        if (!c.AllowBareFallback)
            return No("⑪ 目标线索未解析到 → 禁止裸启动 exe / App Paths（避免误激活无关应用）");
        if (!c.HasContextualLaunch && TargetProcessRunning(c))
            return No("[⑪] 目标进程已在运行且没有带上下文 launch → 跳过裸启动，避免再弹新窗口");

        bool ok = false;
        if (!string.IsNullOrWhiteSpace(c.TargetExe) && File.Exists(c.TargetExe!))
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo(c.TargetExe!) { UseShellExecute = true });
                ev.Add($"裸启动 exe pid={p?.Id}");
                if (p != null) ok = true;
            }
            catch (Exception ex) { ev.Add("裸启动失败: " + ex.Message); }
        }
        if (!ok && !string.IsNullOrWhiteSpace(c.AppName))
        {
            IntPtr r = Shell(c.AppName!);
            ev.Add($"ShellExecute(App Paths: {c.AppName}) = {(long)r}");
            if (r.ToInt64() > 32) ok = true;
        }
        if (!ok && !string.IsNullOrWhiteSpace(c.TargetExe))
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo("cmd.exe")
                {
                    Arguments = "/c start \"\" \"" + c.TargetExe + "\"",
                    UseShellExecute = false, CreateNoWindow = true
                });
                ev.Add($"cmd /c start pid={p?.Id}");
                if (p != null) ok = true;
            }
            catch (Exception ex) { ev.Add("cmd start 失败: " + ex.Message); }
        }
        if (ev.Count == 0) ev.Add("无可启动目标");
        return ok ? Bare(string.Join("；", ev)) : No(string.Join("；", ev));
    }
}


// =============================================================================
//  PUBLIC 2/2：唯一入口。整条链跑完后，由 ResolveFinalCode 一次性把「最终执行结果」
//  映射成码表里的 int；过程的任何一步都不产生返回码。
// =============================================================================
public static class ToastActive
{
    public static int LastCode { get; private set; } = ActiveCodes.ERR_EXCEPTION;
    public static Exception? LastException { get; private set; }
    public static string? LastLogPath { get; private set; }
    public static string DescribeLast() => ActiveCodes.Describe(LastCode);

    public static int Active(
        string? aumid = null,
        string? appName = null,
        string? toastText = null,
        string? launch = null,
        string? protocol = null,
        string? targetExe = null,
        int maxActivations = 1,
        bool dryRun = false,
        bool uiClick = true,
        bool physicalClick = false,
        bool directExe = true,
        bool useWpnDatabase = true,
        bool allowAllLaunches = false,
        bool writeLog = false,
        TextWriter? sink = null)
    {
        LastException = null;
        LastLogPath = null;

        string? url = !string.IsNullOrWhiteSpace(launch) ? launch : protocol;
        bool hasTarget = !string.IsNullOrWhiteSpace(aumid)
                         || !string.IsNullOrWhiteSpace(appName)
                         || !string.IsNullOrWhiteSpace(toastText)
                         || !string.IsNullOrWhiteSpace(url)
                         || !string.IsNullOrWhiteSpace(targetExe);

        // 前置校验只记录「最终执行结果类别」，不在这里返回 int
        FinalKind pre = FinalKind.Success;
        if (!hasTarget) pre = FinalKind.NoTarget;
        else if (maxActivations < 1
                 || (!string.IsNullOrWhiteSpace(url) && !IsLaunchUrl(url!))
                 || (!string.IsNullOrWhiteSpace(targetExe) && !File.Exists(targetExe!)))
            pre = FinalKind.BadArgs;

        UniversalResult? outcome = null;
        Logger? log = null;
        bool comOwned = false;
        try
        {
            if (pre != FinalKind.Success)
            {
                outcome = new UniversalResult { Kind = pre };
            }
            else
            {
                log = new Logger(writeLog);
                LastLogPath = writeLog ? Path.GetFullPath(log.Path) : null;

                int hrCom = Native.CoInitializeEx(IntPtr.Zero, Native.COINIT_APARTMENTTHREADED);
                comOwned = hrCom == 0 || unchecked((uint)hrCom) == 0x00000001u;

                var req = new UniversalRequest
                {
                    Aumid = aumid,
                    AppName = appName,
                    ToastText = toastText,
                    Launch = launch,
                    Protocol = protocol,
                    TargetExe = targetExe,
                    MaxActivations = maxActivations,
                    DryRun = dryRun,
                    UiClick = uiClick,
                    PhysicalClick = physicalClick,
                    DirectExe = directExe,
                    UseWpnDatabase = useWpnDatabase,
                    AllowAllLaunches = allowAllLaunches,
                    WriteLog = writeLog
                };
                outcome = UniversalActivator.Run(req, log);
            }
        }
        catch (Exception ex)
        {
            LastException = ex;
            try { log?.Fail("未捕获异常: " + ex.GetType().Name); } catch { }
            outcome = new UniversalResult { Kind = FinalKind.Exception };
        }
        finally
        {
            if (comOwned) { try { Native.CoUninitialize(); } catch { } }
            try { log?.Dispose(); } catch { }
        }

        // ★ 全函数唯一产生 int 的位置：按最终执行结果查码表
        int code = ResolveFinalCode(outcome ?? new UniversalResult { Kind = FinalKind.Exception });
        LastCode = code;
        try { sink?.WriteLine($"Active() => {code} : {ActiveCodes.Describe(code)}"); } catch { }
        return code;
    }

    /// <summary>小写兼容别名，与 Active 完全等价。</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static int active(
        string? aumid = null, string? appName = null, string? toastText = null,
        string? launch = null, string? protocol = null, string? targetExe = null,
        int maxActivations = 1, bool dryRun = false, bool uiClick = true,
        bool physicalClick = false, bool directExe = true, bool useWpnDatabase = true,
        bool allowAllLaunches = false, bool writeLog = false, TextWriter? sink = null)
        => Active(aumid, appName, toastText, launch, protocol, targetExe, maxActivations,
                  dryRun, uiClick, physicalClick, directExe, useWpnDatabase,
                  allowAllLaunches, writeLog, sink);

    private static int ResolveFinalCode(UniversalResult r)
    {
        switch (r.Kind)
        {
            case FinalKind.Success:
                int c = r.WinnerStage < 0 ? ActiveCodes.STAGE_SHELLEXEC : r.WinnerStage;
                if (r.ColdStart) c |= ActiveCodes.FLAG_COLDSTART;
                if (r.Approx) c |= ActiveCodes.FLAG_APPROX;
                if (r.ActivationCount > 1) c |= ActiveCodes.FLAG_MULTI;
                return c;
            case FinalKind.DryRun:              return ActiveCodes.OK_DRYRUN;
            case FinalKind.DryRunNoAction:      return ActiveCodes.ERR_DRYRUN_NO_ACTION;
            case FinalKind.NoTarget:            return ActiveCodes.ERR_NO_TARGET;
            case FinalKind.BadArgs:             return ActiveCodes.ERR_BAD_ARGS;
            case FinalKind.NoNotificationAccess:return ActiveCodes.ERR_NOTIFICATION_ACCESS;
            case FinalKind.UnresolvedTarget:    return ActiveCodes.ERR_UNRESOLVED_TARGET;
            case FinalKind.Gated:               return ActiveCodes.ERR_GATED;
            case FinalKind.Exception:           return ActiveCodes.ERR_EXCEPTION;
            default:                            return ActiveCodes.ERR_ALL_FAILED;
        }
    }

    internal static bool IsLaunchUrl(string s)
        => !string.IsNullOrWhiteSpace(s) && s.Length < 4096
           && Regex.IsMatch(s, @"^[a-z][a-z0-9+.\-]*://", RegexOptions.IgnoreCase);

    // 供通用链在「只给 AUMID / 应用名」时补出选中通知的文本
    internal static async Task<string?> FillFromNotificationCenterAsync(string? aumid, string? appName)
    {
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed) return null;
            var list = await listener.GetNotificationsAsync(NotificationKinds.Toast);
            foreach (var n in list)
            {
                string id = "", name = "";
                try
                {
                    object? info = n.AppInfo;
                    id = Prop(info, "AppUserModelId") as string ?? "";
                    name = Prop(Prop(info, "DisplayInfo"), "DisplayName") as string ?? "";
                }
                catch { }
                bool match = !string.IsNullOrWhiteSpace(aumid)
                    ? string.Equals(id, aumid, StringComparison.OrdinalIgnoreCase)
                    : (!string.IsNullOrWhiteSpace(appName) && name.Length > 0
                       && name.IndexOf(appName!, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!match) continue;

                var texts = new List<string>();
                try
                {
                    var binding = n.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                    if (binding != null)
                        foreach (var t in binding.GetTextElements())
                            if (!string.IsNullOrWhiteSpace(t?.Text)) texts.Add(t!.Text!.Trim());
                    if (texts.Count == 0 && n.Notification?.Visual != null)
                        foreach (var b in n.Notification.Visual.Bindings)
                            foreach (var t in b.GetTextElements())
                                if (!string.IsNullOrWhiteSpace(t?.Text)) texts.Add(t!.Text!.Trim());
                }
                catch { }
                if (texts.Count > 0) return string.Join(" | ", texts);
            }
        }
        catch { }
        return null;
    }

    internal static object? Prop(object? o, string name)
    {
        if (o == null) return null;
        try { return o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o); }
        catch { return null; }
    }
}

// =============================================================================
//  INTERNAL：合并后的本机 API（原 Win32 + MoreWin32，已去除重复定义与无效成员）
// =============================================================================
internal static class HResults
{
    public const int S_OK = 0;
    public const int NOT_RUN = int.MinValue;   // 表示该步骤根本没执行，区别于 S_OK
    public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    public static string Name(int hr)
    {
        uint u = unchecked((uint)hr);
        return u switch
        {
            0x00000000 => "S_OK",
            0x00000001 => "S_FALSE (成功，COM 已初始化 / 计数未变)",
            0x80004001 => "E_NOTIMPL",
            0x80004002 => "E_NOINTERFACE",
            0x80004003 => "E_POINTER",
            0x80004005 => "E_FAIL",
            0x8000FFFF => "E_UNEXPECTED",
            0x80070002 => "ERROR_FILE_NOT_FOUND",
            0x80070003 => "ERROR_PATH_NOT_FOUND",
            0x80070005 => "E_ACCESSDENIED",
            0x80070057 => "E_INVALIDARG",
            0x80070490 => "ERROR_NOT_FOUND (属性/元素不存在)",
            0x80010106 => "RPC_E_CHANGED_MODE (COM 已按另一种线程模型初始化)",
            0x8001010A => "RPC_E_SERVERCALL_RETRYLATER",
            0x80040154 => "REGDB_E_CLASSNOTREG (CLSID 未注册)",
            0x80040155 => "REGDB_E_INTERFACE",
            0x800401F0 => "CO_E_NOTINITIALIZED",
            0x800401F3 => "CO_E_CLASSSTRING",
            0x80080005 => "CO_E_SERVER_EXEC_FAILURE (LocalServer32 启动失败)",
            0x800706BA => "RPC_S_SERVER_UNAVAILABLE",
            0x80070715 => "ERROR_NO_ASSOCIATION (协议未注册)",
            0x80070483 => "ERROR_NO_ASSOCIATION (ShellExecute)",
            _ => "未映射的 HRESULT"
        };
    }

    public static string Fmt(int hr) => hr == NOT_RUN
        ? "未执行"
        : $"0x{unchecked((uint)hr):X8}  {Name(hr)}";
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct PROPERTYKEY
{
    public Guid fmtid;
    public uint pid;

    public PROPERTYKEY(Guid fmtid, uint pid) { this.fmtid = fmtid; this.pid = pid; }

    private static readonly Guid AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    public static readonly PROPERTYKEY AppUserModel_ID = new(AppUserModel, 5);
    public static readonly PROPERTYKEY AppUserModel_ToastActivatorCLSID = new(AppUserModel, 26);
    public static readonly PROPERTYKEY AppUserModel_RelaunchDisplayNameResource = new(AppUserModel, 2);

    // System.Link.TargetParsingPath
    public static readonly PROPERTYKEY Link_TargetParsingPath =
        new(new Guid("B9B4B3FC-2B51-4A42-B5D8-32414601CF25"), 2);
}

// PROPVARIANT：8 字节 header + 8 字节 union（x86/x64 都是 16 字节）。
// VT_LPWSTR / VT_BSTR / VT_CLSID 的载荷都是指针，统一从 p 读。
[StructLayout(LayoutKind.Explicit, Size = 16)]
internal struct PROPVARIANT
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(2)] public ushort wReserved1;
    [FieldOffset(4)] public ushort wReserved2;
    [FieldOffset(6)] public ushort wReserved3;
    [FieldOffset(8)] public IntPtr p;
}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
internal struct WIN32_FIND_DATAW
{
    public uint dwFileAttributes;
    public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
    public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
    public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
    public uint nFileSizeHigh;
    public uint nFileSizeLow;
    public uint dwReserved0;
    public uint dwReserved1;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
}

[ComImport, Guid("0000010B-0000-0000-C000-000000000046"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPersistFile
{
    [PreserveSig] int GetClassID(out Guid pClassID);
    [PreserveSig] int IsDirty();
    [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
    [PreserveSig] int Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName,
                          [MarshalAs(UnmanagedType.Bool)] bool fRemember);
    [PreserveSig] int SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName);
    [PreserveSig] int GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string? ppszFileName);
}

[ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellLinkW
{
    [PreserveSig] int GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile,
                              int cchMaxPath, ref WIN32_FIND_DATAW pfd, uint fFlags);
    [PreserveSig] int GetIDList(out IntPtr ppidl);
    [PreserveSig] int SetIDList(IntPtr pidl);
    [PreserveSig] int GetDescription([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
    [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
    [PreserveSig] int GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
    [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
    [PreserveSig] int GetArguments([MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
    [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
}

[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig] int GetCount(out uint cProps);
    [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
    [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
    [PreserveSig] int Commit();
}

// Windows 点击操作中心 Toast 时，通过 LocalServer32 拉起进程后调用的接口。
[ComImport, Guid("53E31837-6600-4A81-9395-75CFFE746F94"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INotificationActivationCallback
{
    [PreserveSig]
    int Activate(
        [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
        [MarshalAs(UnmanagedType.LPWStr)] string? invokedArgs,
        IntPtr data,
        uint count);
}

// 打包应用（UWP/MSIX）路径
[ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IApplicationActivationManager
{
    [PreserveSig]
    int ActivateApplication(
        [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
        [MarshalAs(UnmanagedType.LPWStr)] string arguments,
        int options,
        out uint processId);
}

internal sealed class ShortcutInfo
{
    public string Path = "";
    public string? Aumid;
    public string? ActivatorClsid;
    public string? TargetExe;
    public string? TargetArgs;
    public string? AumidSource;          // 哪条读取路径拿到了 AUMID
    public string? ClsidSource;

    // 逐步诊断：不再把「读取失败」和「没有 AUMID」混成一个计数器。
    // 默认 NOT_RUN，避免未执行的步骤被 Fmt 显示成 S_OK 污染直方图。
    public int HrCoCreate = HResults.NOT_RUN;
    public int HrLoad = HResults.NOT_RUN;
    public int HrQiPropertyStore = HResults.NOT_RUN;
    public int HrShellPropStore = HResults.NOT_RUN;   // SHGetPropertyStoreFromParsingName
    public int HrGetId_ViaShellLink = HResults.NOT_RUN;
    public int HrGetId_ViaShellParsing = HResults.NOT_RUN;
    public int HrGetClsid_ViaShellLink = HResults.NOT_RUN;
    public int HrGetClsid_ViaShellParsing = HResults.NOT_RUN;
    public int HrGetPath = HResults.NOT_RUN;
    public string? Error;

    private static bool Failed(int hr) => hr != HResults.NOT_RUN && hr != HResults.S_OK;

    public bool IsReadError => Failed(HrCoCreate) || Failed(HrLoad)
                               || (Failed(HrShellPropStore) && Failed(HrQiPropertyStore))
                               || !string.IsNullOrEmpty(Error);
}

internal sealed class AppFolderEntry
{
    public string Aumid = "";
    public string? Name;
    public string? Path;
    public string? ActivatorClsid;
    public string Source = "shell:AppsFolder";
}

internal sealed class RegAumidEntry
{
    public string Aumid = "";
    public string Source = "";
    public string? CustomActivator;
    public string? DisplayName;
    public string? IconUri;
}

internal sealed class WindowMatch
{
    public IntPtr Hwnd;
    public uint Pid;
    public string ProcessName = "";
    public string Title = "";
    public bool Visible;
    public bool Iconic;
}

internal static partial class Native
{
    internal const uint COINIT_APARTMENTTHREADED = 0x2;
    internal const uint CLSCTX_INPROC_SERVER = 0x1;
    internal const uint CLSCTX_LOCAL_SERVER = 0x4;
    internal const uint CLSCTX_ALL = 0x17;
    internal const uint STGM_READ = 0x0;
    internal const uint STGM_SHARE_DENY_NONE = 0x40;
    internal const uint GPS_DEFAULT = 0x0;
    internal const uint GPS_BESTEFFORT = 0x40;
    internal const uint GPS_EXTRINSICPROPERTIES = 0x200;
    internal const uint GPS_MASK_VALID = 0x1FFF;
    internal const uint SLGP_SHORTPATH = 0x1;
    internal const uint SLGP_UNCPRIORITY = 0x2;
    internal const uint SLGP_RAWPATH = 0x4;

    internal static readonly Guid CLSID_ShellLink = new("00021401-0000-0000-C000-000000000046");
    internal static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    internal static readonly Guid IID_IPersistFile = new("0000010B-0000-0000-C000-000000000046");
    internal static readonly Guid IID_IShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    internal static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    internal static readonly Guid IID_INotificationActivationCallback =
        new("53E31837-6600-4A81-9395-75CFFE746F94");
    internal static readonly Guid CLSID_ApplicationActivationManager =
        new("45BA127D-10A8-46EA-8AB7-56EA9078943C");
    internal static readonly Guid IID_IApplicationActivationManager =
        new("2E941141-7F97-4756-BA1D-9DECDE894A3D");

    [DllImport("ole32.dll", PreserveSig = true)]
    internal static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll", PreserveSig = true)]
    internal static extern void CoUninitialize();

    [DllImport("ole32.dll", PreserveSig = true)]
    internal static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter,
                                              uint dwClsContext, ref Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll", PreserveSig = true)]
    internal static extern int PropVariantClear(ref PROPVARIANT pvar);

    // 让 Shell 属性系统自己解析 .lnk —— 比 IShellLinkW QI IPropertyStore 稳得多。
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    internal static extern int SHGetPropertyStoreFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        uint flags,
        ref Guid riid,
        out IntPtr ppv);

    [DllImport("shell32.dll", PreserveSig = true)]
    internal static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IntPtr ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true, EntryPoint = "ShellExecuteW")]
    internal static extern IntPtr ShellExecuteW(IntPtr hwnd, string? lpOperation, string lpFile,
                                              string? lpParameters, string? lpDirectory, int nShowCmd);

    internal static string? VariantToString(PROPVARIANT pv)
    {
        if (pv.p == IntPtr.Zero) return null;
        try
        {
            return pv.vt switch
            {
                31 => Marshal.PtrToStringUni(pv.p),                                   // VT_LPWSTR
                8 => Marshal.PtrToStringBSTR(pv.p),                                  // VT_BSTR
                72 => Marshal.PtrToStructure<Guid>(pv.p).ToString("B").ToUpperInvariant(), // VT_CLSID
                _ => null
            };
        }
        catch { return null; }
    }

    private static int GetProperty(IntPtr pUnkStore, PROPERTYKEY key, out string? value)
    {
        value = null;
        if (pUnkStore == IntPtr.Zero) return unchecked((int)0x80004003);
        var ps = (IPropertyStore)Marshal.GetObjectForIUnknown(pUnkStore);
        int hr = ps.GetValue(ref key, out PROPVARIANT pv);
        if (hr == HResults.S_OK)
        {
            value = VariantToString(pv);
            PropVariantClear(ref pv);
        }
        return hr;
    }

    /// <summary>
    /// 读取 .lnk。三条路径并用：
    ///   A = SHGetPropertyStoreFromParsingName（Shell 属性系统解析，主路径）
    ///   B = IShellLinkW + IPersistFile + IPropertyStore（兼容旧写法）
    ///   C = IShellLinkW::GetPath / GetArguments（拿目标 exe，用于协议反查和进程匹配）
    /// 每一步的 HRESULT 都单独记录，绝不把「读取失败」计成「没有 AUMID」。
    /// </summary>
    internal static ShortcutInfo ReadShortcut(string path)
    {
        var info = new ShortcutInfo { Path = path };

        // ---------- A：Shell 属性系统 ----------
        {
            IntPtr pStore = IntPtr.Zero;
            try
            {
                Guid iid = IID_IPropertyStore;
                uint flags = GPS_DEFAULT | GPS_BESTEFFORT | GPS_EXTRINSICPROPERTIES;
                int hr = SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, flags, ref iid, out pStore);
                info.HrShellPropStore = hr;
                if (hr == HResults.S_OK && pStore != IntPtr.Zero)
                {
                    PROPERTYKEY keyId = PROPERTYKEY.AppUserModel_ID;
                    info.HrGetId_ViaShellParsing = GetProperty(pStore, keyId, out string? aumid);
                    if (!string.IsNullOrWhiteSpace(aumid))
                    {
                        info.Aumid = aumid;
                        info.AumidSource = "SHGetPropertyStoreFromParsingName (GPS_DEFAULT|BESTEFFORT|EXTRINSIC)";
                    }

                    PROPERTYKEY keyClsid = PROPERTYKEY.AppUserModel_ToastActivatorCLSID;
                    info.HrGetClsid_ViaShellParsing = GetProperty(pStore, keyClsid, out string? clsid);
                    if (!string.IsNullOrWhiteSpace(clsid))
                    {
                        info.ActivatorClsid = clsid;
                        info.ClsidSource = "SHGetPropertyStoreFromParsingName";
                    }

                    GetProperty(pStore, PROPERTYKEY.Link_TargetParsingPath, out string? target);
                    if (!string.IsNullOrWhiteSpace(target) && string.IsNullOrEmpty(info.TargetExe))
                        info.TargetExe = target;
                }
            }
            catch (Exception ex) { info.Error = "ShellParsing: " + ex.GetType().Name + ": " + ex.Message; }
            finally { if (pStore != IntPtr.Zero) Marshal.Release(pStore); }
        }

        // ---------- B / C：IShellLinkW ----------
        Guid clsidShell = CLSID_ShellLink, iidUnk = IID_IUnknown;
        int hrCreate = CoCreateInstance(ref clsidShell, IntPtr.Zero, CLSCTX_ALL, ref iidUnk, out IntPtr pUnk);
        info.HrCoCreate = hrCreate;
        if (hrCreate != HResults.S_OK || pUnk == IntPtr.Zero)
        {
            if (pUnk != IntPtr.Zero) Marshal.Release(pUnk);
            return info;
        }

        IntPtr pPf = IntPtr.Zero, pLink = IntPtr.Zero, pPs = IntPtr.Zero;
        try
        {
            Guid iidPf = IID_IPersistFile;
            int hrQiPf = Marshal.QueryInterface(pUnk, ref iidPf, out pPf);
            if (hrQiPf == HResults.S_OK && pPf != IntPtr.Zero)
            {
                var pf = (IPersistFile)Marshal.GetObjectForIUnknown(pPf);
                // STGM_READ | STGM_SHARE_DENY_NONE，避免共享模式导致的 Load 失败
                int hrLoad = pf.Load(path, STGM_READ | STGM_SHARE_DENY_NONE);
                info.HrLoad = hrLoad;
                if (hrLoad != HResults.S_OK)
                {
                    // 有些 .lnk 对 SHARE_DENY_NONE 敏感，退回纯 STGM_READ 再试一次
                    info.HrLoad = pf.Load(path, STGM_READ);
                }
            }

            Guid iidPs = IID_IPropertyStore;
            int hrQiPs = Marshal.QueryInterface(pUnk, ref iidPs, out pPs);
            info.HrQiPropertyStore = hrQiPs;
            if (hrQiPs == HResults.S_OK && pPs != IntPtr.Zero)
            {
                PROPERTYKEY keyId = PROPERTYKEY.AppUserModel_ID;
                info.HrGetId_ViaShellLink = GetProperty(pPs, keyId, out string? aumid);
                if (string.IsNullOrWhiteSpace(info.Aumid) && !string.IsNullOrWhiteSpace(aumid))
                {
                    info.Aumid = aumid;
                    info.AumidSource = "IShellLinkW / IPropertyStore";
                }

                PROPERTYKEY keyClsid = PROPERTYKEY.AppUserModel_ToastActivatorCLSID;
                info.HrGetClsid_ViaShellLink = GetProperty(pPs, keyClsid, out string? clsid);
                if (string.IsNullOrWhiteSpace(info.ActivatorClsid) && !string.IsNullOrWhiteSpace(clsid))
                {
                    info.ActivatorClsid = clsid;
                    info.ClsidSource = "IShellLinkW / IPropertyStore";
                }
            }

            Guid iidLink = IID_IShellLinkW;
            int hrQiLink = Marshal.QueryInterface(pUnk, ref iidLink, out pLink);
            if (hrQiLink == HResults.S_OK && pLink != IntPtr.Zero)
            {
                var link = (IShellLinkW)Marshal.GetObjectForIUnknown(pLink);
                var sbPath = new StringBuilder(1024);
                var fd = new WIN32_FIND_DATAW();
                int hrPath = link.GetPath(sbPath, sbPath.Capacity, ref fd, SLGP_RAWPATH);
                info.HrGetPath = hrPath;
                if (hrPath == HResults.S_OK && sbPath.Length > 0)
                    info.TargetExe = sbPath.ToString();

                var sbArgs = new StringBuilder(1024);
                if (link.GetArguments(sbArgs, sbArgs.Capacity) == HResults.S_OK && sbArgs.Length > 0)
                    info.TargetArgs = sbArgs.ToString();
            }
        }
        catch (Exception ex) { info.Error = "ShellLink: " + ex.GetType().Name + ": " + ex.Message; }
        finally
        {
            if (pLink != IntPtr.Zero) Marshal.Release(pLink);
            if (pPs != IntPtr.Zero) Marshal.Release(pPs);
            if (pPf != IntPtr.Zero) Marshal.Release(pPf);
            Marshal.Release(pUnk);
        }

        return info;
    }

    internal static List<string> EnumerateLnkFiles()
    {
        var acc = new List<string>();
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
                 })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            Walk(root, acc);
        }
        return acc;
    }

    private static void Walk(string dir, List<string> acc)
    {
        try { foreach (var f in Directory.EnumerateFiles(dir, "*.lnk")) acc.Add(f); } catch { }
        try { foreach (var d in Directory.EnumerateDirectories(dir)) Walk(d, acc); } catch { }
    }

    /// <summary>
    /// 扫描开始菜单。IShellLinkW 是 apartment-threaded，MTA 线程上创建会跨单元 marshaling，
    /// 是上一版「174 个 .lnk 一个 AUMID 都读不到」的可疑根因之一。
    /// v2 把整个扫描放到专用 STA 线程上执行，主线程保持原样。
    /// </summary>
    internal static List<ShortcutInfo> ScanStartMenu(Logger log, out ScanDiagnostics diag)
    {
        List<ShortcutInfo>? result = null;
        ScanDiagnostics? d = null;
        Exception? err = null;
        string initNote = "";

        var t = new Thread(() =>
        {
            int hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
            initNote = HResults.Fmt(hr);
            try
            {
                result = ScanStartMenuCore(log, out ScanDiagnostics coreDiag);
                d = coreDiag;
            }
            catch (Exception ex) { err = ex; }
            finally
            {
                // S_OK / S_FALSE 才对应一次成功的 CoInitialize，需要配对 CoUninitialize
                if (hr == HResults.S_OK || unchecked((uint)hr) == 0x00000001u) CoUninitialize();
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        log.Kv("STA 扫描线程 CoInitializeEx(STA)", initNote);
        if (err != null) log.Warn("STA 扫描线程异常: " + err.GetType().Name + ": " + err.Message);
        diag = d ?? new ScanDiagnostics();
        return result ?? new List<ShortcutInfo>();
    }

    private static List<ShortcutInfo> ScanStartMenuCore(Logger log, out ScanDiagnostics diag)
    {
        diag = new ScanDiagnostics();
        var files = EnumerateLnkFiles();
        diag.TotalLnk = files.Count;
        var result = new List<ShortcutInfo>();

        foreach (var f in files)
        {
            var si = ReadShortcut(f);
            diag.Bump(si);
            if (!string.IsNullOrWhiteSpace(si.Aumid))
            {
                result.Add(si);
            }
            else if (si.IsReadError || !string.IsNullOrEmpty(si.Error))
            {
                // 明确区分「读取失败」与「这个 .lnk 确实没写 AUMID」
                diag.ReadErrors.Add(new KeyValuePair<string, string>(f, si.Error ??
                    $"CoCreate={HResults.Fmt(si.HrCoCreate)} Load={HResults.Fmt(si.HrLoad)} " +
                    $"QIPS={HResults.Fmt(si.HrQiPropertyStore)} ShellPS={HResults.Fmt(si.HrShellPropStore)} " +
                    $"GetId(A/B)={HResults.Fmt(si.HrGetId_ViaShellParsing)}/{HResults.Fmt(si.HrGetId_ViaShellLink)}"));
            }
        }
        diag.WithAumid = result.Count;
        return result;
    }

    /// <summary>
    /// 权威 AUMID 清单：枚举 shell:AppsFolder（等价于 PowerShell Get-StartApps）。
    /// 这里能拿到 UWP/MSIX 与所有开始菜单应用的 AUMID，不依赖 .lnk 属性读取是否成功。
    /// </summary>
    internal static List<AppFolderEntry> EnumerateAppsFolder(Logger log)
    {
        var list = new List<AppFolderEntry>();
        foreach (string ns in new[] { "shell:AppsFolder", "shell:::{4234d49b-0245-4df3-b780-3893944746}" })
        {
            try
            {
                Type? t = Type.GetTypeFromProgID("Shell.Application");
                if (t == null) continue;
                object? shell = Activator.CreateInstance(t);
                if (shell == null) continue;

                object? folder = t.InvokeMember("NameSpace", BindingFlags.InvokeMethod, null, shell,
                                                new object[] { ns });
                if (folder == null) continue;
                object? itemsObj = folder.GetType().InvokeMember("Items", BindingFlags.InvokeMethod,
                                                                  null, folder, null);
                if (itemsObj is not IEnumerable items) continue;

                foreach (object? item in items)
                {
                    if (item == null) continue;
                    var e = new AppFolderEntry { Source = ns };
                    try
                    {
                        e.Aumid = InvokeStr(item, "ExtendedProperty", "System.AppUserModel.ID") ?? "";
                        e.Name = InvokeStr(item, "ExtendedProperty", "System.ApplicationName")
                                 ?? InvokeProp(item, "Name") as string;
                        e.Path = InvokeProp(item, "Path") as string;
                        e.ActivatorClsid = InvokeStr(item, "ExtendedProperty",
                                                     "System.AppUserModel.ToastActivatorCLSID");
                        // 有些投影里 ExtendedProperty 缺失，Path 本身即 AppID（打包应用就是 AUMID）
                        if (string.IsNullOrWhiteSpace(e.Aumid) && !string.IsNullOrWhiteSpace(e.Path))
                        {
                            string p = e.Path!;
                            int cut = p.LastIndexOf('\\');
                            e.Aumid = cut >= 0 ? p.Substring(cut + 1) : p;
                        }
                    }
                    catch { /* 单项失败不影响枚举 */ }
                    if (!string.IsNullOrWhiteSpace(e.Aumid)) list.Add(e);
                }
                if (list.Count > 0) break;
            }
            catch (Exception ex)
            {
                log.Warn($"shell:AppsFolder ({ns}) 枚举失败: {ex.GetType().Name}: {ex.Message}");
            }
        }
        // 去重
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return list.Where(e => seen.Add(e.Aumid)).ToList();
    }

    private static object? InvokeProp(object o, string name)
    {
        try { return o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null); }
        catch { return null; }
    }

    private static string? InvokeStr(object o, string method, string arg)
    {
        try
        {
            object? v = o.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, o,
                                                new object[] { arg });
            return v as string;
        }
        catch { return null; }
    }

    /// <summary>注册表里的 AUMID 清单：HKCU / HKLM / HKCR(合并视图) 三处都查。</summary>
    internal static List<RegAumidEntry> EnumerateRegAumids(Logger log)
    {
        var list = new List<RegAumidEntry>();
        var sources = new (string Label, RegistryKey Hive, string Sub)[]
        {
            ("HKCU\\Software\\Classes\\AppUserModelId", Registry.CurrentUser, @"Software\Classes\AppUserModelId"),
            ("HKLM\\SOFTWARE\\Classes\\AppUserModelId", Registry.LocalMachine, @"SOFTWARE\Classes\AppUserModelId"),
            ("HKCR\\AppUserModelId (合并视图)",       Registry.ClassesRoot,  @"AppUserModelId"),
            ("HKCU\\...\\Notifications\\Settings",    Registry.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings"),
            ("HKCU\\...\\ActivatableClasses\\Package", Registry.CurrentUser,
                    @"Software\Classes\ActivatableClasses\Package")
        };

        foreach (var s in sources)
        {
            try
            {
                using var k = s.Hive.OpenSubKey(s.Sub);
                if (k == null) { log.Kv($"枚举 {s.Label}", "<键不存在>"); continue; }
                var names = k.GetSubKeyNames();
                log.Kv($"枚举 {s.Label}", $"{names.Length} 个子键");
                foreach (var name in names)
                {
                    string rel = s.Sub + "\\" + name;
                    list.Add(new RegAumidEntry
                    {
                        Aumid = name,
                        Source = s.Label,
                        CustomActivator = ReadReg(s.Hive, rel, "CustomActivator"),
                        DisplayName = ReadReg(s.Hive, rel, "DisplayName"),
                        IconUri = ReadReg(s.Hive, rel, "IconUri")
                    });
                }
            }
            catch (Exception ex) { log.Warn($"枚举 {s.Label} 失败: {ex.Message}"); }
        }

        // 去重（保留第一个，即 HKCU 优先）
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return list.Where(e => seen.Add(e.Aumid)).ToList();
    }

    /// <summary>查 AUMID 的 CustomActivator：HKCU → HKLM → HKCR 合并视图，逐个报来源。</summary>
    internal static List<KeyValuePair<string, string?>> LookupCustomActivator(string aumid)
    {
        var hits = new List<KeyValuePair<string, string?>>();
        var hives = new (string Label, RegistryKey Hive, string Sub)[]
        {
            ("HKCU", Registry.CurrentUser, $@"Software\Classes\AppUserModelId\{aumid}"),
            ("HKLM", Registry.LocalMachine, $@"SOFTWARE\Classes\AppUserModelId\{aumid}"),
            ("HKCR(合并视图)", Registry.ClassesRoot, $@"AppUserModelId\{aumid}")
        };
        foreach (var h in hives)
        {
            string? v;
            try { using var k = h.Hive.OpenSubKey(h.Sub); v = k?.GetValue("CustomActivator") as string; }
            catch { v = null; }
            hits.Add(new KeyValuePair<string, string?>(h.Label, v));
        }
        return hits;
    }

    internal static string? ReadReg(RegistryKey hive, string subKey, string? valueName)
    {
        try { using var k = hive.OpenSubKey(subKey); return k?.GetValue(valueName) as string; }
        catch { return null; }
    }

    internal static string? ExtractExe(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var s = command.Trim();
        if (s.StartsWith("\"", StringComparison.Ordinal))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s.Substring(1, end - 1) : s.Substring(1);
        }
        int sp = s.IndexOf(' ');
        return sp > 0 ? s.Substring(0, sp) : s;
    }

    /// <summary>进程内激活探测：枚举顶层窗口，读窗口上的 System.AppUserModel.ID。</summary>
    internal static List<WindowMatch> FindWindowsForAumid(string aumid, Logger log)
    {
        var hits = new List<WindowMatch>();
        if (string.IsNullOrWhiteSpace(aumid)) return hits;
        int scanned = 0, propStoreFail = 0;

        EnumWindows((hwnd, _) =>
        {
            scanned++;
            IntPtr pStore = IntPtr.Zero;
            try
            {
                Guid iid = IID_IPropertyStore;
                int hr = SHGetPropertyStoreForWindow(hwnd, ref iid, out pStore);
                if (hr != HResults.S_OK || pStore == IntPtr.Zero) { propStoreFail++; return true; }

                PROPERTYKEY key = PROPERTYKEY.AppUserModel_ID;
                int hrGet = GetProperty(pStore, key, out string? windowAumid);
                if (hrGet != HResults.S_OK || string.IsNullOrWhiteSpace(windowAumid)) return true;
                if (!string.Equals(windowAumid, aumid, StringComparison.OrdinalIgnoreCase)) return true;

                GetWindowThreadProcessId(hwnd, out uint pid);
                var sb = new StringBuilder(512);
                GetWindowTextW(hwnd, sb, sb.Capacity);
                string pname = "?";
                try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); pname = p.ProcessName; }
                catch { }

                hits.Add(new WindowMatch
                {
                    Hwnd = hwnd,
                    Pid = pid,
                    ProcessName = pname,
                    Title = sb.ToString(),
                    Visible = IsWindowVisible(hwnd),
                    Iconic = IsIconic(hwnd)
                });
            }
            catch { }
            finally { if (pStore != IntPtr.Zero) Marshal.Release(pStore); }
            return true;
        }, IntPtr.Zero);

        log.Kv("枚举顶层窗口数", scanned);
        log.Kv("SHGetPropertyStoreForWindow 失败数", propStoreFail);
        return hits;
    }

    /// <summary>反查：哪些 URL 协议的 shell\open\command 指向这个 exe。</summary>
    internal static List<string> FindProtocolsForExe(string? exe)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(exe)) return found;
        string leaf;
        try { leaf = Path.GetFileName(exe); } catch { return found; }
        if (string.IsNullOrWhiteSpace(leaf)) return found;

        try
        {
            using var root = Registry.ClassesRoot.OpenSubKey("");
            if (root == null) return found;
            foreach (string sub in root.GetSubKeyNames())
            {
                if (sub.IndexOf('.') >= 0 || sub.Length > 40) continue;
                string? cmd = ReadReg(Registry.ClassesRoot, sub + @"\shell\open\command", null);
                if (cmd == null) continue;
                if (cmd.IndexOf(leaf, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // URL Protocol 值存在（哪怕是空串）即表示这是 URL 协议而非文件扩展名关联
                    string? urlProto = ReadReg(Registry.ClassesRoot, sub, "URL Protocol");
                    if (urlProto != null) found.Add(sub + "://");
                }
            }
        }
        catch { }
        return found.Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
    }
}

internal sealed class ScanDiagnostics
{
    public int TotalLnk;
    public int WithAumid;
    public readonly Dictionary<string, int> Histogram = new(StringComparer.Ordinal);
    public readonly List<KeyValuePair<string, string>> ReadErrors = new();

    public void Bump(ShortcutInfo s)
    {
        Add("A:SHGetPropertyStoreFromParsingName", s.HrShellPropStore);
        Add("A:GetValue(ID)", s.HrGetId_ViaShellParsing);
        Add("A:GetValue(CLSID)", s.HrGetClsid_ViaShellParsing);
        Add("B:CoCreateInstance", s.HrCoCreate);
        Add("B:IPersistFile.Load", s.HrLoad);
        Add("B:QI(IPropertyStore)", s.HrQiPropertyStore);
        Add("B:GetValue(ID)", s.HrGetId_ViaShellLink);
        Add("B:GetValue(CLSID)", s.HrGetClsid_ViaShellLink);
        Add("C:IShellLinkW.GetPath", s.HrGetPath);
    }

    private void Add(string step, int hr)
    {
        string key = step + " -> " + HResults.Fmt(hr);
        Histogram[key] = Histogram.TryGetValue(key, out int c) ? c + 1 : 1;
    }
}

internal static partial class Native
{
    internal const uint ASSOCF_NONE = 0;
    internal const int ASSOCSTR_COMMAND = 1;
    internal const int ASSOCSTR_EXECUTABLE = 2;
    internal const int ASSOCSTR_FRIENDLYAPPNAME = 4;

    internal const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
    internal const uint SEE_MASK_FLAG_LOG_USAGE = 0x04000000;
    internal const uint SEE_MASK_NOASYNC = 0x00000100;
    internal const int SW_SHOWNORMAL = 1;
    internal const int SW_SHOW = 5;

    internal const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    internal const uint MOUSEEVENTF_LEFTUP = 0x0004;
    internal const uint WM_COPYDATA = 0x004A;
    internal const uint SMTO_ABORTIFHUNG = 0x0002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct SHELLEXECUTEINFO
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpDirectory;
        public int nShow;
        public IntPtr hInstApp;
        public IntPtr lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon;
        public IntPtr hProcess;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW", PreserveSig = true)]
    internal static extern int AssocQueryStringW(uint flags, int str, string pszExtra,
                                               string? pszVerb, StringBuilder pszOut,
                                               ref uint pcchOut);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "ShellExecuteExW", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO lpExecInfo);

    [DllImport("kernel32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll", PreserveSig = true)]
    internal static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindWindowW", PreserveSig = true)]
    internal static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW", PreserveSig = true)]
    internal static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint Msg, IntPtr wParam,
                                                    ref COPYDATASTRUCT lParam, uint fuFlags,
                                                    uint uTimeout, out IntPtr lpdwResult);

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    /// <summary>查协议的注册命令 / 可执行文件（AssocQueryString，v1-v3 从未调用）。</summary>
    internal static string? AssocQuery(int assocStr, string scheme, string? verb = "open")
    {
        uint cch = 2048;
        var sb = new StringBuilder((int)cch);
        int hr = AssocQueryStringW(ASSOCF_NONE, assocStr, scheme, verb, sb, ref cch);
        return hr == 0 ? sb.ToString() : null;
    }

    /// <summary>ShellExecuteEx 带 hProcess，能观察到系统是否真的拉起了进程。</summary>
    internal static (bool ok, IntPtr hProcess, long instApp) ShellExecuteExObserve(string url)
    {
        var sei = new SHELLEXECUTEINFO
        {
            cbSize = Marshal.SizeOf<SHELLEXECUTEINFO>(),
            fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_LOG_USAGE,
            hwnd = IntPtr.Zero,
            lpVerb = "open",
            lpFile = url,
            lpParameters = "",
            lpDirectory = "",
            nShow = SW_SHOWNORMAL,
            hInstApp = IntPtr.Zero,
            lpIDList = IntPtr.Zero,
            lpClass = "",
            hkeyClass = IntPtr.Zero,
            dwHotKey = 0,
            hIcon = IntPtr.Zero,
            hProcess = IntPtr.Zero
        };
        bool ok = ShellExecuteExW(ref sei);
        return (ok, sei.hProcess, sei.hInstApp.ToInt64());
    }

    /// <summary>物理鼠标点击（比 UIA InvokePattern 更底层，走完全相同的系统输入路径）。</summary>
    internal static void PhysicalClick(int x, int y)
    {
        SetCursorPos(x, y);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    /// <summary>WM_COPYDATA 把 launch URL 直接发给已运行实例（Electron 单实例常用）。</summary>
    internal static (bool ok, IntPtr result) SendUrl(IntPtr hwnd, string url)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(url + "\0");
        IntPtr mem = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, mem, bytes.Length);
            var cds = new COPYDATASTRUCT
            {
                dwData = IntPtr.Zero,
                cbData = bytes.Length,
                lpData = mem
            };
            IntPtr ret = SendMessageTimeoutW(hwnd, WM_COPYDATA, IntPtr.Zero, ref cds,
                                             SMTO_ABORTIFHUNG, 1500, out IntPtr result);
            return (ret != IntPtr.Zero, result);
        }
        finally { Marshal.FreeHGlobal(mem); }
    }


    // ==================== v7 通用窗口扫描 / 聚焦（任意程序） ====================

    internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", PreserveSig = true)]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW", PreserveSig = true)]
    internal static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW", PreserveSig = true)]
    internal static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", PreserveSig = true)]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", PreserveSig = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool BringWindowToTop(IntPtr hWnd);

    internal const int SW_RESTORE = 9;

    internal sealed class WinInfo
    {
        public IntPtr Hwnd;
        public uint Pid;
        public string ProcessName = "";
        public string ExePath = "";
        public string Title = "";
        public string ClassName = "";
        public bool Visible;
        public bool Iconic;
        public override string ToString()
            => $"hwnd=0x{Hwnd.ToInt64():X} pid={Pid} {ProcessName} [{Title}] {ClassName}";
    }

    /// <summary>枚举所有顶层窗口，带进程名 / exe 路径 / 标题 / 类名，用于「相同名字的窗口」匹配。</summary>
    internal static List<WinInfo> EnumerateWindows()
    {
        var list = new List<WinInfo>();
        try
        {
            EnumWindows((h, _) =>
            {
                var w = new WinInfo { Hwnd = h };
                try
                {
                    GetWindowThreadProcessId(h, out uint pid);
                    w.Pid = pid;
                    if (pid != 0)
                    {
                        try
                        {
                            var proc = System.Diagnostics.Process.GetProcessById((int)pid);
                            w.ProcessName = proc.ProcessName ?? "";
                            try { w.ExePath = proc.MainModule?.FileName ?? ""; } catch { }
                        }
                        catch { }
                    }
                }
                catch { }
                var sb = new StringBuilder(512);
                GetWindowTextW(h, sb, sb.Capacity); w.Title = sb.ToString();
                var cb = new StringBuilder(256);
                GetClassNameW(h, cb, cb.Capacity); w.ClassName = cb.ToString();
                w.Visible = IsWindowVisible(h);
                w.Iconic = IsIconic(h);
                list.Add(w);
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return list;
    }

    /// <summary>把窗口带到前台；返回「前台窗口确实变成了它」。</summary>
    internal static bool Focus(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        bool ok = false;
        try
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
            else ShowWindow(hwnd, SW_SHOW);
            BringWindowToTop(hwnd);
            ok = SetForegroundWindow(hwnd);
        }
        catch { }
        System.Threading.Thread.Sleep(180);
        bool became = GetForegroundWindow() == hwnd;
        return ok || became;
    }

}

