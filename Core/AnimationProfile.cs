namespace NotchPeninsula
{
    /// <summary>
    /// 全局动画档位（注册表 AnimationLevel）：0 效果为主 / 1 默认 / 2 性能为主。
    /// 缺省 1 —— 老版本升级读不到该键时也落默认档，动画观感与既有版本完全一致。
    ///
    /// <para>性能档不逐处改动画常量，而是由 <see cref="Duration(double)"/> 把时长压到
    /// 极小正值（一帧内必然走完）。用极小正值而非 0，避免各处 t=elapsed/duration 除零。</para>
    /// </summary>
    public static class AnimationProfile
    {
        public const string SettingKey = "AnimationLevel";

        public const int Effects = 0;
        public const int Default = 1;
        public const int Performance = 2;

        private static int _level = Default;

        public static int Level
        {
            get => _level;
            set => _level = value < Effects ? Effects : value > Performance ? Performance : value;
        }

        /// <summary>性能档关闭全部动画；效果档与默认档保持既有动画。</summary>
        public static bool AnimationsEnabled => _level != Performance;

        /// <summary>动画时长缩放：性能档一帧走完，其余档原样返回。</summary>
        public static double Duration(double seconds) => _level == Performance ? 0.0001 : seconds;

        /// <summary>动画时长缩放（float 重载）。</summary>
        public static float Duration(float seconds) => _level == Performance ? 0.0001f : seconds;

        /// <summary>品牌分镜时长（秒）：效果 10 / 默认 7 / 性能 0（不播）。</summary>
        public static double BrandIntroSeconds => _level switch
        {
            Effects => 10.0,
            Default => 5.0,
            _ => 0.0
        };
    }
}
