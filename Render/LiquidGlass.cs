namespace NotchPeninsula
{
    /// <summary>
    /// 旧版液态玻璃（CPU 光栅合成）已下线，这里只保留仍被引用的档位设置与抓屏节拍。
    /// 液态玻璃合成统一由 <see cref="LiquidRustRenderer"/>（D3D12 重制版）完成。
    /// </summary>
    internal static class LiquidGlass
    {
        // 玻璃渲染参数在 _levels 中的下标（沿用旧档位映射，LiquidRustMaterial 共用抓屏节拍）。
        public const int P_Blur = 0;
        public const int P_Refraction = 1;
        public const int P_Rim = 3;
        public const int P_Thickness = 4;
        public const int P_Frost = 7;
        public const int P_CaptureHz = 9;

        public const int ParamCount = 11;
        public const int MaxLevel = 4;

        // 抓屏刷新间隔（ms）：0 = 不限速。
        private static readonly int[] CaptureMsTable = { 1000, 500, 250, 160, 0 };

        /// <summary>后台抓屏线程的刷新节拍（ms）。</summary>
        public static int RefreshMs => CaptureMsTable[_levels[P_CaptureHz]];

        // 所有滑块统一 5 档（0..4）。
        private static readonly int[] _levels = { 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 0 };

        // 模糊档位对应的半径（逻辑像素）：实况窗面板兜底模糊按它换算 sigma。
        private static readonly int[] BlurRadiusTable = { 0, 2, 4, 6, 10 };

        /// <summary>当前「模糊」档位对应的 sigma（半径 / 2.7）。</summary>
        public static float BlurSigma
        {
            get
            {
                int r = BlurRadiusTable[_levels[P_Blur]];
                return r <= 0 ? 0f : r / 2.7f;
            }
        }

        // GDI 抓屏按 1/2 采样，DXGI 保持 1:1。
        public const float CaptureDownscale = 2f;

        /// <summary>「刷新」滑轨 5 档的显示文本。</summary>
        public static string[] ValueTexts(int index) =>
            index == P_CaptureHz
                ? ["1s", "0.5s", "250ms", "160ms", "0ms"]
                : ["最低", "偏低", "标准", "偏高", "最高"];

        public static int GetLevel(int index) => index >= 0 && index < ParamCount ? _levels[index] : 0;

        public static void SetLevel(int index, int value)
        {
            if (index < 0 || index >= ParamCount) return;
            int v = value < 0 ? 0 : (value > MaxLevel ? MaxLevel : value);
            if (_levels[index] == v) return;
            _levels[index] = v;
            // 抓屏节拍（RefreshMs）由后台线程每轮现读、不影响玻璃成品像素，不触发 Rust 成品缓存作废；
            // 其余档位（BlurSigma 等）变化会改渲染参数，立即作废缓存让下一帧按新参数重算。
            if (index != P_CaptureHz) LiquidRustRenderer.InvalidateResults();
        }
    }
}
