using System.IO;
using SkiaSharp;

namespace NotchPeninsula.JsCompat;

/// <summary>
/// 岛仔画布 <c>image</c> 图元用的小图缓存。
///
/// <para>插件的图标 / 队徽都是几十像素的 png，一张也就几 KB，但每帧解码必然掉帧，
/// 所以按「绝对路径 + 文件时间」缓存 SKBitmap：文件换了（拖新版插件覆盖）自动重新解码。</para>
///
/// <para><b>线程</b>：解析在后台刷新线程、绘制在渲染线程，两个都可能第一次碰到同一张图，
/// 全部走同一把锁；返回的 SKBitmap 只是读，不做任何修改。</para>
/// </summary>
internal static class Images
{
    private const int MaxEntries = 64;            // 单个插件最多十几张图，64 张够所有插件错峰
    private const long MaxBytes = 24 * 1024 * 1024;   // 解码后总内存上限

    private sealed class Entry
    {
        public SKBitmap Bitmap = null!;
        public DateTime Stamp;
        public long Length;
        public long Bytes;
        public long LastUse;
    }

    private static readonly Dictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();
    private static long _totalBytes;
    private static long _clock;

    /// <summary>取一张图；文件不存在 / 不是图片 / 超限都返回 null（画布就跳过这个节点）。</summary>
    public static SKBitmap? Get(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;

        DateTime stamp;
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (info.Length > 4 * 1024 * 1024) return null;   // 4 MiB 以上的图不适合塞进岛里
            stamp = info.LastWriteTimeUtc;
            length = info.Length;
        }
        catch { return null; }

        lock (Gate)
        {
            if (Cache.TryGetValue(path, out var hit))
            {
                if (hit.Stamp == stamp && hit.Length == length)
                {
                    hit.LastUse = ++_clock;
                    return hit.Bitmap;
                }
                Drop(path, hit);
            }

            SKBitmap? bitmap;
            try
            {
                using var stream = File.OpenRead(path);
                bitmap = SKBitmap.Decode(stream);
            }
            catch (Exception ex)
            {
                Logger.Debug($"[JsCompat] 图片解码失败 {Path.GetFileName(path)}: {ex.Message}");
                return null;
            }

            if (bitmap == null) return null;

            var entry = new Entry
            {
                Bitmap = bitmap,
                Stamp = stamp,
                Length = length,
                Bytes = (long)bitmap.Width * bitmap.Height * 4,
                LastUse = ++_clock,
            };
            Cache[path] = entry;
            _totalBytes += entry.Bytes;

            Trim();
            return bitmap;
        }
    }

    private static void Drop(string path, Entry entry)
    {
        Cache.Remove(path);
        _totalBytes -= entry.Bytes;
        try { entry.Bitmap.Dispose(); } catch { }
    }

    /// <summary>超限就淘汰最久没用的（数量 + 内存两条线）。</summary>
    private static void Trim()
    {
        while (Cache.Count > MaxEntries || _totalBytes > MaxBytes)
        {
            string? oldestKey = null;
            long oldest = long.MaxValue;
            foreach (var (key, value) in Cache)
            {
                if (value.LastUse >= oldest) continue;
                oldest = value.LastUse;
                oldestKey = key;
            }

            if (oldestKey == null) return;
            Drop(oldestKey, Cache[oldestKey]);
        }
    }
}
