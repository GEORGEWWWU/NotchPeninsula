using System;
using System.Diagnostics;
using System.Security.Principal;

namespace NotchPeninsula
{
    /// <summary>
    /// 提权自启：仅「以管理员身份运行」时可用。用 schtasks 建 /RL HIGHEST 的登录触发任务，
    /// 让 NPS 开机以最高权限启动且不再弹 UAC；普通运行维持 HKCU\Run。
    ///
    /// <para>「提权偏好」与「任务真实存在」分开：偏好写注册表供 UI 单选反映，
    /// 真实状态由 schtasks /Query 查（带短缓存，避免每次绘制都起进程）。</para>
    /// </summary>
    internal static class AdminHelper
    {
        private const string TaskName = "NotchPeninsulaElevated";
        private const string SettingKey = "ElevatedAutoStart";

        private static bool? _isAdmin;

        /// <summary>当前进程是否以管理员身份运行（结果缓存，进程生命周期内不变）。</summary>
        public static bool IsRunningAsAdmin =>
            _isAdmin ??= new WindowsPrincipal(WindowsIdentity.GetCurrent())
                .IsInRole(WindowsBuiltInRole.Administrator);

        /// <summary>用户偏好：是否用提权方式开机自启（与自启主开关独立）。</summary>
        public static bool ElevatedAutoStartRequested { get; set; }

        // schtasks /Query 要起一个进程，不能每次 IsAutoStartEnabled 都查；短缓存即可。
        private static DateTime _lastQuery = DateTime.MinValue;
        private static bool _cachedTaskEnabled;
        private static readonly TimeSpan QueryTtl = TimeSpan.FromSeconds(3);

        private static ProcessStartInfo NewSchtasks()
        {
            return new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
        }

        private static bool Run(ProcessStartInfo psi)
        {
            try
            {
                using var p = Process.Start(psi);
                if (p == null) return false;
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(5000)) return false;
                if (p.ExitCode != 0)
                    Logger.Warn($"[提权自启] schtasks 返回 {p.ExitCode}: {stdout.Trim()} {stderr.Trim()}");
                return p.ExitCode == 0;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[提权自启] schtasks 调用失败：{ex.Message}");
                return false;
            }
        }

        /// <summary>任务是否真实存在（带 3 秒缓存）。</summary>
        public static bool IsElevatedAutoStartEnabled()
        {
            if (DateTime.Now - _lastQuery < QueryTtl) return _cachedTaskEnabled;
            _lastQuery = DateTime.Now;
            try
            {
                var psi = NewSchtasks();
                psi.ArgumentList.Add("/Query");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(TaskName);
                using var p = Process.Start(psi);
                if (p == null) return _cachedTaskEnabled = false;
                string stdout = p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                if (!p.WaitForExit(5000)) return _cachedTaskEnabled;
                return _cachedTaskEnabled = p.ExitCode == 0 && stdout.Contains(TaskName, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Logger.Debug($"[提权自启] 查询任务失败：{ex.Message}");
                return _cachedTaskEnabled = false;
            }
        }

        /// <summary>
        /// 生成计划任务 XML。用 XML 而不是 /SC ONLOGON /RL HIGHEST 命令行开关，是因为开关版
        /// 建出来的任务带默认「只在交流电下启动」，笔记本拔电登录就不跑；这里把电池相关条件
        /// 全部关掉，并显式写「登录时触发 + 交互式令牌 + 最高权限」。
        /// </summary>
        private static string BuildTaskXml(string exe)
        {
            string user = XmlEscape(WindowsIdentity.GetCurrent().Name);
            string cmd = XmlEscape(exe);
            string dir = XmlEscape(System.IO.Path.GetDirectoryName(exe) ?? "");
            return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>NotchPeninsula 提权开机自启</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{user}</UserId>
      <Delay>PT5S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{user}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{cmd}</Command>
      <WorkingDirectory>{dir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";
        }

        private static string XmlEscape(string s) => s
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;");

        /// <summary>建立或删除提权自启计划任务。非管理员直接拒绝。</summary>
        public static bool SetElevatedAutoStart(bool enable)
        {
            _lastQuery = DateTime.MinValue;   // 令缓存立即失效
            if (!IsRunningAsAdmin) return false;

            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return false;
                bool ok = false;
                string xmlPath = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(), "nps-task-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    System.IO.File.WriteAllText(xmlPath, BuildTaskXml(exe), System.Text.Encoding.Unicode);
                    var psi = NewSchtasks();
                    psi.ArgumentList.Add("/Create");
                    psi.ArgumentList.Add("/TN");
                    psi.ArgumentList.Add(TaskName);
                    psi.ArgumentList.Add("/XML");
                    psi.ArgumentList.Add(xmlPath);
                    psi.ArgumentList.Add("/F");
                    ok = Run(psi);
                    if (ok) Logger.Info($"[提权自启] 已创建最高权限登录任务：{exe}");
                }
                catch (Exception ex) { Logger.Warn($"[提权自启] 创建任务失败：{ex.Message}"); }
                finally { try { System.IO.File.Delete(xmlPath); } catch { } }
                _cachedTaskEnabled = ok;
                return ok;
            }

            bool removed = false;
            try
            {
                var psi = NewSchtasks();
                psi.ArgumentList.Add("/Delete");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(TaskName);
                psi.ArgumentList.Add("/F");
                removed = Run(psi);
                if (removed) Logger.Info("[提权自启] 已删除登录任务");
            }
            catch (Exception ex) { Logger.Warn($"[提权自启] 删除任务失败：{ex.Message}"); }
            _cachedTaskEnabled = false;
            return removed;
        }
    }
}
