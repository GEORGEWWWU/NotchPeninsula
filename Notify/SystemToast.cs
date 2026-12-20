using System.Diagnostics;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace NotchPeninsula
{
    /// <summary>
    /// Windows 系统通知（WinRT Toast）：带「全部更新 / 打开插件市场」两个按钮。
    ///
    /// <para>
    /// 未打包的桌面程序发 Toast 依赖两样东西：一个已注册的 AUMID，以及按钮要用的协议。
    /// 两者都在 <see cref="EnsureRegistered"/> 里按当前用户写注册表（首次发送时做一次）：
    /// <c>HKCU\Software\Classes\AppUserModelId\NotchPeninsula.Desktop</c> 给显示名与图标，
    /// <c>HKCU\Software\Classes\nps</c> 把 nps:// 交给本程序（<c>--nps-action=…</c>）。
    /// </para>
    ///
    /// <para>
    /// 企业策略 / 精简系统里 <see cref="ToastNotificationManager.CreateToastNotifier(string)"/> 可能静默失败，
    /// 所以这里一切异常都返回 false，由调用方退回内置提醒 —— 系统通知这条渠道坏掉不能拖垮提醒本身。
    /// </para>
    /// </summary>
    internal static class SystemToast
    {
        private const string Aumid = "NotchPeninsula.Desktop";
        private const string ProtocolName = "nps";

        private static bool _initTried;
        private static bool _initOk;

        /// <summary>发一条「插件可更新」通知。返回 false = 没发出去，调用方应退回内置提醒。</summary>
        public static bool ShowUpdateToast(int count, string names)
        {
            try
            {
                if (!EnsureRegistered()) return false;

                string xml =
                    "<toast activationType=\"protocol\" launch=\"" + ProtocolName + ":market\">" +
                    "<visual><binding template=\"ToastGeneric\">" +
                    "<text>发现 " + count + " 个插件可更新</text>" +
                    "<text>" + Escape(names) + "</text>" +
                    "</binding></visual>" +
                    "<actions>" +
                    "<action content=\"全部更新\" activationType=\"protocol\" arguments=\"" + ProtocolName + ":update-all\" />" +
                    "<action content=\"打开插件市场\" activationType=\"protocol\" arguments=\"" + ProtocolName + ":market\" />" +
                    "</actions>" +
                    "</toast>";

                var doc = new XmlDocument();
                doc.LoadXml(xml);

                var toast = new ToastNotification(doc) { Tag = "nps-plugin-update" };
                ToastNotificationManager.CreateToastNotifier(Aumid).Show(toast);

                Logger.Info($"[插件更新] 已发送系统通知（{count} 个可更新）");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("[插件更新] 系统通知发送失败，改用内置提醒：" + ex.Message);
                return false;
            }
        }

        /// <summary>AUMID + nps:// 协议注册。只尝试一次，失败就永久走降级链。</summary>
        private static bool EnsureRegistered()
        {
            if (_initTried) return _initOk;
            _initTried = true;

            try
            {
                string exe = Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (exe.Length == 0) return false;

                using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + Aumid))
                {
                    key?.SetValue("DisplayName", "NotchPeninsula");
                    key?.SetValue("IconUri", exe);
                }

                using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProtocolName))
                {
                    key?.SetValue("", "URL:NotchPeninsula 插件更新动作");
                    key?.SetValue("URL Protocol", "");
                }

                using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ProtocolName + @"\shell\open\command"))
                    key?.SetValue("", "\"" + exe + "\" --nps-action=%1");

                _initOk = true;
                Logger.Info($"[插件更新] 已注册系统通知身份：AUMID={Aumid}，协议 {ProtocolName}:// → {exe}");
            }
            catch (Exception ex)
            {
                Logger.Warn("[插件更新] 注册系统通知身份失败（将一直使用内置提醒）：" + ex.Message);
                _initOk = false;
            }

            return _initOk;
        }

        private static string Escape(string s)
            => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }
}
