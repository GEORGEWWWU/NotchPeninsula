using SkiaSharp;

namespace NotchPeninsula
{
    public partial class ConsoleWindow
    {
        private float _personalizeScroll;
        private const float PERSONALIZE_WHEEL_STEP = 48f;

        private const float MEDIA_PERS_ROW0_Y = 42f;
        private const float MEDIA_PERS_ROW_H = 30f;
        private const int MediaPersSliderCount = 6;
        private const float MEDIA_PERS_CARD_H = MEDIA_PERS_ROW0_Y + MediaPersSliderCount * MEDIA_PERS_ROW_H + CARD_BOTTOM_PAD;

        private const float SPEC_PERS_ROW0_Y = 42f;
        private const float SPEC_PERS_ROW_H = 32f;
        private const int SpecPersRowCount = 5;
        private const float SPEC_PERS_CARD_H = SPEC_PERS_ROW0_Y + SpecPersRowCount * SPEC_PERS_ROW_H + CARD_BOTTOM_PAD;

        private const float PERS_CARD_RESET_W = 72f;
        private const float PERS_CARD_RESET_H = 24f;
        private const float PERS_SLIDER_LABEL_W = 84f;
        private const float PERS_SLIDER_VALUE_W = 48f;
        private const float PERS_SLIDER_HIT_PAD = 6f;

        private static readonly string[] MediaPersLabels =
        [
            "字体大小",
            "文字水平偏移",
            "文字垂直偏移",
            "封面圆角",
            "封面水平偏移",
            "封面垂直偏移"
        ];

        private static readonly string[] SpectrumBandLabels = ["4段", "5段", "6段"];
        private static readonly string[] SpectrumColorLabels = ["白色", "跟随主题", "专辑取色", "粉色", "蓝色", "绿色", "彩虹"];
        private static readonly string[] SpectrumSliderLabels = ["灵敏度", "触发阈值", "回落速度"];

        private int _draggedMediaSlider = -1;
        private int _hoveredMediaSlider = -1;
        private bool _hoveredMediaPersReset;

        private int _draggedSpectrumSlider = -1;
        private int _hoveredSpectrumSlider = -1;
        private int _hoveredSpectrumBand = -1;
        private bool _hoveredSpectrumPersReset;

        private float PersonalizeBaseLeftBottom =>
            ShowOpacityCard
                ? OPACITY_CARD_Y + OPACITY_CARD_H
                : RHYTHM_ROW_Y + TOGGLE_CARD_H;

        private float PersonalizeBaseRightBottom =>
            Renderer.IslandLiquidGlass || Renderer.IslandLiquidRust
                ? GLASS_CARD_Y + GlassCardH
                : SIZE_CARD_Y + 150f;

        private void GetAdaptivePersonalizeCards(out SKRect mediaCard, out SKRect spectrumCard, out float totalContentBottom)
        {
            float leftY = PersonalizeBaseLeftBottom + CARD_GAP;
            float rightY = PersonalizeBaseRightBottom + CARD_GAP;

            SKRect PlaceCard(float height)
            {
                bool onLeft = leftY <= rightY;
                float x0 = onLeft ? CONTENT_L : RightColumnLeft;
                float x1 = onLeft ? LeftColumnRight : WIDTH - CONTENT_RM;
                float top = onLeft ? leftY : rightY;
                if (onLeft) leftY += height + CARD_GAP;
                else rightY += height + CARD_GAP;
                float screenTop = TITLE_BAR_HEIGHT + top - _personalizeScroll;
                return new SKRect(x0, screenTop, x1, screenTop + height);
            }

            mediaCard = PlaceCard(MEDIA_PERS_CARD_H);
            spectrumCard = PlaceCard(SPEC_PERS_CARD_H);
            totalContentBottom = MathF.Max(leftY, rightY) - CARD_GAP;
        }

        private float GetPersonalizeMaxScroll()
        {
            GetAdaptivePersonalizeCards(out _, out _, out float contentBottom);
            float visibleH = ContentBottom - TITLE_BAR_HEIGHT;
            return MathF.Max(0f, contentBottom + CARD_BOTTOM_PAD - visibleH);
        }

        private bool ScrollPersonalizePage(float px)
        {
            float maxScroll = GetPersonalizeMaxScroll();
            float target = Math.Clamp(_personalizeScroll - px, 0f, maxScroll);
            if (Math.Abs(target - _personalizeScroll) <= 0.5f) return false;
            _personalizeScroll = target;
            return true;
        }

        private SKRect MediaPersResetRect(SKRect card)
            => new(card.Right - 16f - PERS_CARD_RESET_W, card.Top + 10f, card.Right - 16f, card.Top + 10f + PERS_CARD_RESET_H);

        private SKRect SpectrumPersResetRect(SKRect card)
            => new(card.Right - 16f - PERS_CARD_RESET_W, card.Top + 10f, card.Right - 16f, card.Top + 10f + PERS_CARD_RESET_H);

        private SKRect MediaPersSliderTrack(SKRect card, int index)
        {
            float y = card.Top + MEDIA_PERS_ROW0_Y + index * MEDIA_PERS_ROW_H + 12.5f;
            return new SKRect(card.Left + 16f + PERS_SLIDER_LABEL_W, y - 12f,
                card.Right - 16f - PERS_SLIDER_VALUE_W, y + 12f);
        }

        private SKRect SpectrumBandSegRect(SKRect card)
        {
            float y = card.Top + SPEC_PERS_ROW0_Y + 2f;
            const float w = 144f;
            return new SKRect(card.Right - 16f - w, y, card.Right - 16f, y + 24f);
        }

        private SKRect SpectrumColorDropdownRect()
        {
            GetAdaptivePersonalizeCards(out _, out var specCard, out _);
            float y = specCard.Top + SPEC_PERS_ROW0_Y + SPEC_PERS_ROW_H + 1f;
            return new SKRect(specCard.Right - 16f - PERSONALIZE_DD_W, y, specCard.Right - 16f, y + PERSONALIZE_DD_H);
        }

        private SKRect SpectrumSliderTrack(SKRect card, int sliderIndex)
        {
            int row = sliderIndex + 2;
            float y = card.Top + SPEC_PERS_ROW0_Y + row * SPEC_PERS_ROW_H + 14f;
            return new SKRect(card.Left + 16f + PERS_SLIDER_LABEL_W, y - 12f,
                card.Right - 16f - PERS_SLIDER_VALUE_W, y + 12f);
        }

        private static (int Min, int Max, int Step, int Value) GetMediaSliderSpec(int index) => index switch
        {
            0 => (Renderer.MediaFontSizeOffsetMin, Renderer.MediaFontSizeOffsetMax, 1, Renderer.MediaFontSizeOffset),
            1 => (Renderer.MediaTextOffsetXMin, Renderer.MediaTextOffsetXMax, 1, Renderer.MediaTextOffsetX),
            2 => (Renderer.MediaTextOffsetYMin, Renderer.MediaTextOffsetYMax, 1, Renderer.MediaTextOffsetY),
            3 => (Renderer.MediaCoverRadiusMin, Renderer.MediaCoverRadiusMax, 1, Renderer.MediaCoverRadius),
            4 => (Renderer.MediaCoverOffsetXMin, Renderer.MediaCoverOffsetXMax, 1, Renderer.MediaCoverOffsetX),
            _ => (Renderer.MediaCoverOffsetYMin, Renderer.MediaCoverOffsetYMax, 1, Renderer.MediaCoverOffsetY)
        };

        private static string FormatMediaSliderValue(int index, int value) => index switch
        {
            3 => $"{value} px",
            _ => value > 0 ? $"+{value} px" : $"{value} px"
        };

        private static void ApplyMediaSliderValue(int index, int value)
        {
            switch (index)
            {
                case 0:
                    Renderer.MediaFontSizeOffset = value;
                    Program.SaveSetting(Renderer.MediaFontSizeOffsetKey, Renderer.MediaFontSizeOffset);
                    break;
                case 1:
                    Renderer.MediaTextOffsetX = value;
                    Program.SaveSetting(Renderer.MediaTextOffsetXKey, Renderer.MediaTextOffsetX);
                    break;
                case 2:
                    Renderer.MediaTextOffsetY = value;
                    Program.SaveSetting(Renderer.MediaTextOffsetYKey, Renderer.MediaTextOffsetY);
                    break;
                case 3:
                    Renderer.MediaCoverRadius = value;
                    Program.SaveSetting(Renderer.MediaCoverRadiusKey, Renderer.MediaCoverRadius);
                    break;
                case 4:
                    Renderer.MediaCoverOffsetX = value;
                    Program.SaveSetting(Renderer.MediaCoverOffsetXKey, Renderer.MediaCoverOffsetX);
                    break;
                case 5:
                    Renderer.MediaCoverOffsetY = value;
                    Program.SaveSetting(Renderer.MediaCoverOffsetYKey, Renderer.MediaCoverOffsetY);
                    break;
            }
        }

        private static (int Min, int Max, int Step, int Value) GetSpectrumSliderSpec(int index) => index switch
        {
            0 => (Renderer.SpectrumSensitivityMin, Renderer.SpectrumSensitivityMax, 10, Renderer.SpectrumSensitivity),
            1 => (Renderer.SpectrumThresholdMin, Renderer.SpectrumThresholdMax, 5, Renderer.SpectrumThreshold),
            _ => (Renderer.SpectrumDecayMin, Renderer.SpectrumDecayMax, 1, Renderer.SpectrumDecay)
        };

        private static string FormatSpectrumSliderValue(int index, int value) => index switch
        {
            0 => $"{value / 100f:F1}x",
            1 => $"{value}%",
            _ => $"{value}%"
        };

        private static void ApplySpectrumSliderValue(int index, int value)
        {
            switch (index)
            {
                case 0:
                    Renderer.SpectrumSensitivity = value;
                    Program.SaveSetting(Renderer.SpectrumSensitivityKey, Renderer.SpectrumSensitivity);
                    break;
                case 1:
                    Renderer.SpectrumThreshold = value;
                    Program.SaveSetting(Renderer.SpectrumThresholdKey, Renderer.SpectrumThreshold);
                    break;
                case 2:
                    Renderer.SpectrumDecay = value;
                    Program.SaveSetting(Renderer.SpectrumDecayKey, Renderer.SpectrumDecay);
                    break;
            }
        }

        private static int SliderValueAt(SKRect track, int min, int max, int step, int x)
        {
            float t = Math.Clamp((x - track.Left) / Math.Max(1f, track.Width), 0f, 1f);
            float raw = min + t * (max - min);
            int snapped = min + (int)MathF.Round((raw - min) / step) * step;
            return Math.Clamp(snapped, min, max);
        }

        private void RenderMediaPersonalizeCard(SKCanvas canvas, SKRect card)
        {
            DrawSettingsCard(canvas, card);
            canvas.DrawText("媒体控制", card.Left + 16f, card.Top + 26f, _uiTextPaint);
            DrawSettingsButton(canvas, MediaPersResetRect(card), "恢复默认", _hoveredMediaPersReset);

            for (int i = 0; i < MediaPersSliderCount; i++)
            {
                var track = MediaPersSliderTrack(card, i);
                var (min, max, _, val) = GetMediaSliderSpec(i);
                float t = (val - min) / (float)(max - min);
                bool hovered = _hoveredMediaSlider == i || _draggedMediaSlider == i;
                float railY = track.MidY;
                float textY = railY + 4.5f;

                canvas.DrawText(MediaPersLabels[i], card.Left + 16f, textY, _uiTextPaint);
                DrawSliderTrack(canvas, track.Left, track.Right, railY, track.Left + track.Width * t, hovered);

                string valStr = FormatMediaSliderValue(i, val);
                float valX = card.Right - 16f - _uiTextPaint.MeasureText(valStr);
                canvas.DrawText(valStr, valX, textY, _uiTextPaint);
            }
        }

        private void RenderSpectrumPersonalizeCard(SKCanvas canvas, SKRect card)
        {
            DrawSettingsCard(canvas, card);
            canvas.DrawText("律动频谱", card.Left + 16f, card.Top + 26f, _uiTextPaint);
            DrawSettingsButton(canvas, SpectrumPersResetRect(card), "恢复默认", _hoveredSpectrumPersReset);

            // 行 0：频谱段数（4段 / 5段 / 6段 分段按钮）
            var segRect = SpectrumBandSegRect(card);
            canvas.DrawText("频谱段数", card.Left + 16f, segRect.MidY + 4.5f, _uiTextPaint);
            int selectedBand = Math.Clamp(Renderer.SpectrumBandCount - Renderer.SpectrumBandCountMin, 0, SpectrumBandLabels.Length - 1);
            DrawSegmented(canvas, segRect.Left, segRect.Top, segRect.Width, segRect.Height,
                SpectrumBandLabels, selectedBand, _hoveredSpectrumBand);

            // 行 1：频谱颜色（下拉框）
            var ddRect = SpectrumColorDropdownRect();
            canvas.DrawText("频谱颜色", card.Left + 16f, ddRect.MidY + 4.5f, _uiTextPaint);
            DrawPersonalizeDropdown(canvas, DropdownKind.SpectrumColor);

            // 行 2~4：灵敏度 / 触发阈值 / 回落速度（滑杆）
            for (int i = 0; i < SpectrumSliderLabels.Length; i++)
            {
                var track = SpectrumSliderTrack(card, i);
                var (min, max, _, val) = GetSpectrumSliderSpec(i);
                float t = (val - min) / (float)(max - min);
                bool hovered = _hoveredSpectrumSlider == i || _draggedSpectrumSlider == i;
                float railY = track.MidY;
                float textY = railY + 4.5f;

                canvas.DrawText(SpectrumSliderLabels[i], card.Left + 16f, textY, _uiTextPaint);
                DrawSliderTrack(canvas, track.Left, track.Right, railY, track.Left + track.Width * t, hovered);

                string valStr = FormatSpectrumSliderValue(i, val);
                float valX = card.Right - 16f - _uiTextPaint.MeasureText(valStr);
                canvas.DrawText(valStr, valX, textY, _uiTextPaint);
            }
        }

        private int HitMediaPersSlider(SKRect card, int x, int y)
        {
            if (y < TITLE_BAR_HEIGHT || y >= ContentBottom) return -1;
            for (int i = 0; i < MediaPersSliderCount; i++)
            {
                var hit = MediaPersSliderTrack(card, i);
                hit.Inflate(PERS_SLIDER_HIT_PAD, 0f);
                if (hit.Contains(x, y)) return i;
            }
            return -1;
        }

        private int HitSpectrumPersSlider(SKRect card, int x, int y)
        {
            if (y < TITLE_BAR_HEIGHT || y >= ContentBottom) return -1;
            for (int i = 0; i < SpectrumSliderLabels.Length; i++)
            {
                var hit = SpectrumSliderTrack(card, i);
                hit.Inflate(PERS_SLIDER_HIT_PAD, 0f);
                if (hit.Contains(x, y)) return i;
            }
            return -1;
        }

        private int HitSpectrumBandSegment(SKRect card, int x, int y)
        {
            if (y < TITLE_BAR_HEIGHT || y >= ContentBottom) return -1;
            var segRect = SpectrumBandSegRect(card);
            if (!segRect.Contains(x, y)) return -1;
            return SegmentIndexAt(SpectrumBandLabels, segRect.Width, fitLabels: false, x - segRect.Left);
        }

        private bool HandleAdaptivePersonalizeClick(IntPtr hwnd, int x, int y)
        {
            GetAdaptivePersonalizeCards(out var mediaCard, out var specCard, out _);

            if (MediaPersResetRect(mediaCard).Contains(x, y))
            {
                Renderer.ResetMediaControlPersonalize();
                _hoveredMediaPersReset = false;
                Render();
                return true;
            }

            if (SpectrumPersResetRect(specCard).Contains(x, y))
            {
                Renderer.ResetSpectrumPersonalize();
                _hoveredSpectrumPersReset = false;
                Render();
                return true;
            }

            int bandIdx = HitSpectrumBandSegment(specCard, x, y);
            if (bandIdx >= 0)
            {
                int bands = Renderer.SpectrumBandCountMin + bandIdx;
                if (Renderer.SpectrumBandCount != bands)
                {
                    Renderer.SpectrumBandCount = bands;
                    Program.SaveSetting(Renderer.SpectrumBandCountKey, bands);
                    Render();
                }
                return true;
            }

            int mediaSlider = HitMediaPersSlider(mediaCard, x, y);
            if (mediaSlider >= 0)
            {
                _draggedMediaSlider = _hoveredMediaSlider = mediaSlider;
                var (min, max, step, _) = GetMediaSliderSpec(mediaSlider);
                int val = SliderValueAt(MediaPersSliderTrack(mediaCard, mediaSlider), min, max, step, x);
                Win32.SetCapture(hwnd);
                ApplyMediaSliderValue(mediaSlider, val);
                Render();
                return true;
            }

            int specSlider = HitSpectrumPersSlider(specCard, x, y);
            if (specSlider >= 0)
            {
                _draggedSpectrumSlider = _hoveredSpectrumSlider = specSlider;
                var (min, max, step, _) = GetSpectrumSliderSpec(specSlider);
                int val = SliderValueAt(SpectrumSliderTrack(specCard, specSlider), min, max, step, x);
                Win32.SetCapture(hwnd);
                ApplySpectrumSliderValue(specSlider, val);
                Render();
                return true;
            }

            return false;
        }
    }
}
