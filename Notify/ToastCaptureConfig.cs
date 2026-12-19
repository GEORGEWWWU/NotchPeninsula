namespace NotchPeninsula
{
    /// <summary>
    /// 系统通知捕获方式（设置 → 通用设置 → 系统消息通知）。
    /// 两档：
    ///   · 数据库（默认）：直接读系统通知库 wpndatabase.db（与 Wacisland 同一思路），
    ///     文件变了才查增量，性能更优；库不可用时自动回退轮询并记日志，也可在设置里手动切回轮询；
    ///   · 轮询：原来的 UserNotificationListener.GetNotificationsAsync 定时轮询，更稳定但更耗性能。
    /// 老版本没有这个注册表键，缺省按数据库处理（升级即切换）。
    /// </summary>
    internal static class ToastCaptureConfig
    {
        internal const string SettingKey = "ToastCaptureMode";
        internal const int Database = 0;
        internal const int Polling = 1;

        internal static readonly string[] ModeLabels = ["数据库", "轮询"];

        private static int _mode = Database;

        internal static int Mode => Volatile.Read(ref _mode);
        internal static bool UseDatabase => Mode == Database;

        /// <summary>数据库直读监听当前是否真的在跑（权限提示条据此判断是否还需要提醒开系统权限）。</summary>
        internal static volatile bool DatabaseActive;

        internal static event Action? Changed;

        internal static void Load(int raw) =>
            Volatile.Write(ref _mode, raw == Polling ? Polling : Database);

        internal static void SetMode(int mode)
        {
            int next = mode == Polling ? Polling : Database;
            if (Interlocked.Exchange(ref _mode, next) == next) return;
            Program.SaveSetting(SettingKey, next);
            try { Changed?.Invoke(); } catch { }
        }

        internal static string HintFor(int mode) => mode == Polling
            ? "更稳定，但更消耗性能"
            : "性能更优，若不可用请换回轮询";
    }
}
