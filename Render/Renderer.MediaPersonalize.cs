using Microsoft.Win32;
using SkiaSharp;

namespace NotchPeninsula
{
    public static partial class Renderer
    {
        // ---- 媒体控制深度个性化 ----
        internal const string MediaFontSizeOffsetKey = "MediaFontSizeOffset";
        internal const string MediaTextOffsetXKey = "MediaTextOffsetX";
        internal const string MediaTextOffsetYKey = "MediaTextOffsetY";
        internal const string MediaCoverRadiusKey = "MediaCoverRadius";
        internal const string MediaCoverOffsetXKey = "MediaCoverOffsetX";
        internal const string MediaCoverOffsetYKey = "MediaCoverOffsetY";

        internal const int MediaFontSizeOffsetMin = -3;
        internal const int MediaFontSizeOffsetMax = 6;
        internal const int MediaTextOffsetXMin = -20;
        internal const int MediaTextOffsetXMax = 20;
        internal const int MediaTextOffsetYMin = -10;
        internal const int MediaTextOffsetYMax = 10;
        internal const int MediaCoverRadiusMin = 0;
        internal const int MediaCoverRadiusMax = 27;
        internal const int MediaCoverRadiusDefault = 14;
        internal const int MediaCoverOffsetXMin = -20;
        internal const int MediaCoverOffsetXMax = 20;
        internal const int MediaCoverOffsetYMin = -10;
        internal const int MediaCoverOffsetYMax = 10;

        private static volatile int _mediaFontSizeOffset;
        private static volatile int _mediaTextOffsetX;
        private static volatile int _mediaTextOffsetY;
        private static volatile int _mediaCoverRadius = MediaCoverRadiusDefault;
        private static volatile int _mediaCoverOffsetX;
        private static volatile int _mediaCoverOffsetY;

        public static int MediaFontSizeOffset
        {
            get => _mediaFontSizeOffset;
            set
            {
                int clamped = Math.Clamp(value, MediaFontSizeOffsetMin, MediaFontSizeOffsetMax);
                if (_mediaFontSizeOffset == clamped) return;
                _mediaFontSizeOffset = clamped;
                InvalidateMediaTextMetrics();
            }
        }

        public static int MediaTextOffsetX
        {
            get => _mediaTextOffsetX;
            set => _mediaTextOffsetX = Math.Clamp(value, MediaTextOffsetXMin, MediaTextOffsetXMax);
        }

        public static int MediaTextOffsetY
        {
            get => _mediaTextOffsetY;
            set => _mediaTextOffsetY = Math.Clamp(value, MediaTextOffsetYMin, MediaTextOffsetYMax);
        }

        public static int MediaCoverRadius
        {
            get => _mediaCoverRadius;
            set => _mediaCoverRadius = Math.Clamp(value, MediaCoverRadiusMin, MediaCoverRadiusMax);
        }

        public static int MediaCoverOffsetX
        {
            get => _mediaCoverOffsetX;
            set => _mediaCoverOffsetX = Math.Clamp(value, MediaCoverOffsetXMin, MediaCoverOffsetXMax);
        }

        public static int MediaCoverOffsetY
        {
            get => _mediaCoverOffsetY;
            set => _mediaCoverOffsetY = Math.Clamp(value, MediaCoverOffsetYMin, MediaCoverOffsetYMax);
        }

        // ---- 律动频谱深度个性化 ----
        internal const string SpectrumBandCountKey = "SpectrumBandCount";
        internal const string SpectrumColorModeKey = "SpectrumColorMode";
        internal const string SpectrumSensitivityKey = "SpectrumSensitivity";
        internal const string SpectrumThresholdKey = "SpectrumThreshold";
        internal const string SpectrumDecayKey = "SpectrumDecay";

        internal const int SpectrumBandCountMin = 4;
        internal const int SpectrumBandCountMax = 6;
        internal const int SpectrumBandCountDefault = 5;

        internal const int SpectrumSensitivityMin = 50;   // 0.5x
        internal const int SpectrumSensitivityMax = 250;  // 2.5x
        internal const int SpectrumSensitivityDefault = 100; // 1.0x

        internal const int SpectrumThresholdMin = 0;      // 0%
        internal const int SpectrumThresholdMax = 50;     // 50%
        internal const int SpectrumThresholdDefault = 0;

        internal const int SpectrumDecayMin = 5;          // 0.05
        internal const int SpectrumDecayMax = 40;         // 0.40
        internal const int SpectrumDecayDefault = 12;     // 0.12

        public enum MediaSpectrumColorMode
        {
            White = 0,
            Theme = 1,
            Artwork = 2,
            Pink = 3,
            Blue = 4,
            Green = 5,
            Rainbow = 6
        }

        private static volatile int _spectrumBandCount = SpectrumBandCountDefault;
        private static volatile int _spectrumColorMode = (int)MediaSpectrumColorMode.White;
        private static volatile int _spectrumSensitivity = SpectrumSensitivityDefault;
        private static volatile int _spectrumThreshold = SpectrumThresholdDefault;
        private static volatile int _spectrumDecay = SpectrumDecayDefault;

        public static int SpectrumBandCount
        {
            get => _spectrumBandCount;
            set => _spectrumBandCount = Math.Clamp(value, SpectrumBandCountMin, SpectrumBandCountMax);
        }

        public static MediaSpectrumColorMode SpectrumColorMode
        {
            get => (MediaSpectrumColorMode)_spectrumColorMode;
            set => _spectrumColorMode = Math.Clamp((int)value, 0, (int)MediaSpectrumColorMode.Rainbow);
        }

        public static int SpectrumSensitivity
        {
            get => _spectrumSensitivity;
            set => _spectrumSensitivity = Math.Clamp(value, SpectrumSensitivityMin, SpectrumSensitivityMax);
        }

        public static int SpectrumThreshold
        {
            get => _spectrumThreshold;
            set => _spectrumThreshold = Math.Clamp(value, SpectrumThresholdMin, SpectrumThresholdMax);
        }

        public static int SpectrumDecay
        {
            get => _spectrumDecay;
            set => _spectrumDecay = Math.Clamp(value, SpectrumDecayMin, SpectrumDecayMax);
        }

        internal static float SpectrumSensitivityFactor => _spectrumSensitivity / 100f;
        internal static float SpectrumThresholdNorm => _spectrumThreshold / 100f;
        internal static float SpectrumDecayFactor => _spectrumDecay / 100f;

        internal static void LoadMediaPersonalizeSettings(RegistryKey key)
        {
            MediaFontSizeOffset = ReadIntSetting(key, MediaFontSizeOffsetKey, 0);
            MediaTextOffsetX = ReadIntSetting(key, MediaTextOffsetXKey, 0);
            MediaTextOffsetY = ReadIntSetting(key, MediaTextOffsetYKey, 0);
            MediaCoverRadius = ReadIntSetting(key, MediaCoverRadiusKey, MediaCoverRadiusDefault);
            MediaCoverOffsetX = ReadIntSetting(key, MediaCoverOffsetXKey, 0);
            MediaCoverOffsetY = ReadIntSetting(key, MediaCoverOffsetYKey, 0);

            SpectrumBandCount = ReadIntSetting(key, SpectrumBandCountKey, SpectrumBandCountDefault);
            SpectrumColorMode = (MediaSpectrumColorMode)ReadIntSetting(key, SpectrumColorModeKey, (int)MediaSpectrumColorMode.White);
            SpectrumSensitivity = ReadIntSetting(key, SpectrumSensitivityKey, SpectrumSensitivityDefault);
            SpectrumThreshold = ReadIntSetting(key, SpectrumThresholdKey, SpectrumThresholdDefault);
            SpectrumDecay = ReadIntSetting(key, SpectrumDecayKey, SpectrumDecayDefault);
        }

        private static int ReadIntSetting(RegistryKey key, string name, int fallback)
        {
            object? val = key.GetValue(name);
            return val is int i ? i : fallback;
        }

        internal static void ResetMediaControlPersonalize()
        {
            MediaFontSizeOffset = 0;
            MediaTextOffsetX = 0;
            MediaTextOffsetY = 0;
            MediaCoverRadius = MediaCoverRadiusDefault;
            MediaCoverOffsetX = 0;
            MediaCoverOffsetY = 0;

            Program.SaveSetting(MediaFontSizeOffsetKey, 0);
            Program.SaveSetting(MediaTextOffsetXKey, 0);
            Program.SaveSetting(MediaTextOffsetYKey, 0);
            Program.SaveSetting(MediaCoverRadiusKey, MediaCoverRadiusDefault);
            Program.SaveSetting(MediaCoverOffsetXKey, 0);
            Program.SaveSetting(MediaCoverOffsetYKey, 0);
        }

        internal static void ResetSpectrumPersonalize()
        {
            SpectrumBandCount = SpectrumBandCountDefault;
            SpectrumColorMode = MediaSpectrumColorMode.White;
            SpectrumSensitivity = SpectrumSensitivityDefault;
            SpectrumThreshold = SpectrumThresholdDefault;
            SpectrumDecay = SpectrumDecayDefault;

            Program.SaveSetting(SpectrumBandCountKey, SpectrumBandCountDefault);
            Program.SaveSetting(SpectrumColorModeKey, (int)MediaSpectrumColorMode.White);
            Program.SaveSetting(SpectrumSensitivityKey, SpectrumSensitivityDefault);
            Program.SaveSetting(SpectrumThresholdKey, SpectrumThresholdDefault);
            Program.SaveSetting(SpectrumDecayKey, SpectrumDecayDefault);
        }

        private static void InvalidateMediaTextMetrics()
        {
            _fallbackWidths.Clear();
            _titleMeasureText = "";
            _lastMediaTitle = "";
            _lastMediaArtist = "";
        }

        private static readonly SKColor[] SpectrumRainbowColors =
        [
            new SKColor(255, 107, 107),
            new SKColor(255, 179, 71),
            new SKColor(255, 230, 109),
            new SKColor(107, 229, 154),
            new SKColor(92, 196, 255),
            new SKColor(186, 134, 255)
        ];

        internal static SKColor ResolveSpectrumBarColor(int bandIndex, int bandCount,
            SKBitmap? artwork, int coverGeneration, byte alpha)
        {
            return SpectrumColorMode switch
            {
                MediaSpectrumColorMode.Theme => _currentTextColor.WithAlpha(alpha),
                MediaSpectrumColorMode.Artwork => ImmersiveAccentColor(artwork, coverGeneration, alpha),
                MediaSpectrumColorMode.Pink => new SKColor(255, 138, 178, alpha),
                MediaSpectrumColorMode.Blue => new SKColor(102, 194, 255, alpha),
                MediaSpectrumColorMode.Green => new SKColor(112, 232, 158, alpha),
                MediaSpectrumColorMode.Rainbow => SpectrumRainbowColors[
                    Math.Clamp(bandCount <= 1 ? 0 : bandIndex * (SpectrumRainbowColors.Length - 1) / (bandCount - 1),
                        0, SpectrumRainbowColors.Length - 1)].WithAlpha(alpha),
                _ => SKColors.White.WithAlpha(alpha)
            };
        }
    }
}
