namespace NotchPeninsula
{
    /// <summary>
    /// 开场「动画选项」（注册表 AnimationLevel，沿用旧键名以保留用户已选档位）：
    /// 0 完整 = 全动画（图标 + 全称 + 高亮 + 收拢）/ 1 默认 = 部分（只放图标 + NPS 缩写）/ 2 性能 = 默认界面（不播开场动画）。
    ///
    /// <para>⚠ 只控制开场分镜，<b>不再影响其它任何动画</b>：侧栏滑动、行悬停、提醒淡入、静默缩放、
    /// 实况窗等全部保持默认时长。Duration / AnimationsEnabled 仅为兼容旧调用点保留，行为恒为默认。</para>
    /// </summary>
    public static class AnimationProfile
    {
        public const string SettingKey = "AnimationLevel";

        public const int Effects = 0;       // 完整：全动画
        public const int Default = 1;       // 默认：部分（图标 + NPS）
        public const int Performance = 2;   // 性能：不播开场，其余动画照常

        private static int _introLevel = Default;

        /// <summary>开场动画选项：0 完整 / 1 默认 / 2 性能。</summary>
        public static int IntroLevel
        {
            get => _introLevel;
            set => _introLevel = value < Effects ? Effects : value > Performance ? Performance : value;
        }

        /// <summary>其它动画恒按默认执行（本设置只管开场分镜，不动别的动画）。</summary>
        public static bool AnimationsEnabled => true;

        /// <summary>其它动画时长：原样返回，不再被开场选项压成一帧。</summary>
        public static double Duration(double seconds) => seconds;

        /// <summary>其它动画时长（float 重载）：原样返回。</summary>
        public static float Duration(float seconds) => seconds;

        /// <summary>开场分镜时长（秒）：完整 6 / 默认 3.5 / 性能 0（不播）。</summary>
        public static double BrandIntroSeconds => _introLevel switch
        {
            Effects => 6.0,
            Default => 3.5,
            _ => 0.0
        };

        /// <summary>是否播完整版（全称揭字 + 高亮 + 收拢）；默认/性能档为 false。</summary>
        public static bool BrandIntroFull => _introLevel == Effects;
    }
}
