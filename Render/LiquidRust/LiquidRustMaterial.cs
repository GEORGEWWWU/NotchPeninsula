namespace NotchPeninsula;

/// <summary>
/// 液态玻璃的专属参数组，直接对应 liquid-rust 的 Material::clear() 旋钮
/// （Apple 套件的 Clear Glass：锁屏/控制中心那款，亮暗两面同色调、无白化自适应）。
/// 旧的 6 档液态玻璃已下线，这里是设置页唯一在用的玻璃参数组。
/// 默认值（按截图定稿）：折射偏低、深度最低、色散偏低、模糊偏低、铺展/高光/边缘光/描边标准、抓屏刷新 0ms。
/// </summary>
internal static class LiquidRustMaterial
{
    internal const int Refraction = 0, Depth = 1, Dispersion = 2, Frost = 3;
    internal const int Splay = 4, Specular = 5, Rim = 6, Edge = 7;
    // 第 9 档不是材质旋钮，而是全局抓屏节拍（与旧玻璃共用 LiquidGlass.P_CaptureHz）。
    // 放在末尾不动前 8 个材质索引；滑块显示 1s/0.5s/250ms/160ms/0ms。
    internal const int CaptureHz = 8;

    internal static readonly string[] Keys =
    [
        "LiquidRustRefraction", "LiquidRustDepth", "LiquidRustDispersion", "LiquidRustFrost",
        "LiquidRustSplay", "LiquidRustSpecular", "LiquidRustRim", "LiquidRustEdge",
        "LiquidRustCaptureHz"
    ];

    internal static readonly string[] Labels = ["折射", "深度", "色散", "模糊", "铺展", "高光", "边缘光", "描边", "抓屏刷新"];
    internal static readonly string[] Levels = ["最低", "偏低", "标准", "偏高", "最高"];
    //                            折射  深度  色散  模糊  铺展  高光  边缘光  描边  抓屏刷新
    private static readonly int[] DefaultLevels = [1, 0, 1, 1, 2, 2, 2, 2, 4];
    private static readonly int[] Settings = (int[])DefaultLevels.Clone();

    internal static int DefaultLevel(int index) => DefaultLevels[index];
    internal static int MaxLevel => Levels.Length - 1;
    internal static int GetLevel(int index) => index == CaptureHz
        ? LiquidGlass.GetLevel(LiquidGlass.P_CaptureHz)
        : Volatile.Read(ref Settings[index]);
    internal static void SetLevel(int index, int level)
    {
        if (index == CaptureHz)
        {
            // 抓屏节拍由后台线程每轮现读，不改合成像素：LiquidGlass.SetLevel(P_CaptureHz) 内部不触发缓存作废
            LiquidGlass.SetLevel(LiquidGlass.P_CaptureHz, Math.Clamp(level, 0, MaxLevel));
            return;
        }
        int v = Math.Clamp(level, 0, MaxLevel);
        if (Volatile.Read(ref Settings[index]) == v) return;
        Volatile.Write(ref Settings[index], v);
        // 材质数值变了：成品缓存键不含材质，必须立即作废，用户调参后下一帧就按新参数重算
        LiquidRustRenderer.InvalidateResults();
    }

    // Material::clear() 的 8 个旋钮，按 5 档展开。单位：depth/frost 为 pt。
    private static readonly float[][] Values =
    [
        [0f, 0.35f, 0.7f, 1.0f, 1.4f],       // refraction
        [10f, 20f, 30f, 45f, 60f],           // depth
        [0f, 0.1f, 0.2f, 0.35f, 0.5f],       // dispersion
        [0f, 3f, 6f, 10f, 16f],              // frost
        [0f, 0.1f, 0.2f, 0.35f, 0.5f],       // splay
        [0f, 0.2f, 0.4f, 0.55f, 0.7f],       // specular
        [0f, 0.08f, 0.157f, 0.25f, 0.4f],    // rim
        [0f, 0.1f, 0.2f, 0.35f, 0.5f],       // edge
        [1000f, 500f, 250f, 160f, 0f],       // capture Hz（占位，实际走 LiquidGlass）
    ];

    internal static float Value(int index) => Values[index][GetLevel(index)];
}

/// <summary>设置页用：按当前材质切换 6 档旧玻璃 / 8 档 Rust 参数组。</summary>
internal static class IslandGlassParams
{
    private static bool Rust => Renderer.IslandLiquidRust;

    internal static string[] Keys => Rust ? LiquidRustMaterial.Keys : GlassMaterial.Keys;
    internal static string[] Labels => Rust ? LiquidRustMaterial.Labels : GlassMaterial.Labels;
    internal static string[] Levels => Rust ? LiquidRustMaterial.Levels : GlassMaterial.Levels;
    internal static int MaxLevel => Rust ? LiquidRustMaterial.MaxLevel : GlassMaterial.MaxLevel;
    internal static int Count => Keys.Length;

    internal static int GetLevel(int index) => Rust ? LiquidRustMaterial.GetLevel(index) : GlassMaterial.GetLevel(index);
    internal static int DefaultLevel(int index) => Rust ? LiquidRustMaterial.DefaultLevel(index) : GlassMaterial.DefaultLevel(index);

    internal static void Apply(int index, int level, Action<string, int> save)
    {
        if (Rust)
        {
            LiquidRustMaterial.SetLevel(index, level);
            save(LiquidRustMaterial.Keys[index], LiquidRustMaterial.GetLevel(index));
        }
        else
        {
            GlassMaterial.SetLevel(index, level);
            save(GlassMaterial.Keys[index], GlassMaterial.GetLevel(index));
        }
    }

    internal static void ResetDefaults(Action<string, int> save)
    {
        for (int i = 0; i < Count; i++) Apply(i, DefaultLevel(i), save);
    }

    /// <summary>滑轨右侧的数值文字：旧玻璃的模糊/折射用「关轻中强」，刷新用频率，其余用档位名。</summary>
    internal static string[] ValueLabels(int index, string[] refreshLabels)
    {
        if (Rust) return index == LiquidRustMaterial.CaptureHz ? refreshLabels : Levels;
        return index switch
        {
            GlassMaterial.Blur or GlassMaterial.Refraction => GlassMaterial.BlurLabels,
            GlassMaterial.CaptureRate => refreshLabels,
            _ => GlassMaterial.Levels
        };
    }
}
