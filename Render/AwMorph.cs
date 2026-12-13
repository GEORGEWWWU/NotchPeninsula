using System;
using System.Collections.Generic;
using SkiaSharp;

namespace NotchPeninsula
{
    /// <summary>一个重采样后的子路径：64 个按弧长等距的点（24×24 坐标系）。</summary>
    internal sealed class AwMorphSub
    {
        public readonly float[] X = new float[AwMorph.Samples];
        public readonly float[] Y = new float[AwMorph.Samples];

        /// <summary>采样点的质心，形变的平移分量从它插值到目标质心。</summary>
        public float Cx, Cy;

        public float Length;

        public bool Closed;
    }

    /// <summary>24×24 viewBox 的线描图标（Lucide / morphicons 同源数据），附带重采样后的形变数据。</summary>
    internal sealed class AwMorphIcon
    {
        public readonly string Name;
        public readonly SKPath[] Parts;
        public readonly AwMorphSub[] Subs;
        public readonly float MidX, MidY;

        public AwMorphIcon(string name, params string[] parts)
        {
            Name = name;
            Parts = new SKPath[parts.Length];
            var subs = new List<AwMorphSub>(parts.Length);
            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < parts.Length; i++)
            {
                var path = SKPath.ParseSvgPathData(parts[i]) ?? new SKPath();
                Parts[i] = path;
                var b = path.Bounds;
                if (b.Left < minX) minX = b.Left;
                if (b.Top < minY) minY = b.Top;
                if (b.Right > maxX) maxX = b.Right;
                if (b.Bottom > maxY) maxY = b.Bottom;
                AwMorph.SampleContours(path, subs);
            }
            Subs = subs.ToArray();
            MidX = (minX + maxX) / 2f;
            MidY = (minY + maxY) / 2f;
        }
    }

    /// <summary>一对已配好、已做完 Procrustes 对齐的子路径；插值时直接用。</summary>
    internal sealed class AwMorphPair
    {
        public readonly float[] AX = new float[AwMorph.Samples];
        public readonly float[] AY = new float[AwMorph.Samples];
        public readonly float[] BX = new float[AwMorph.Samples];
        public readonly float[] BY = new float[AwMorph.Samples];

        public float Acx, Acy, Bcx, Bcy;

        /// <summary>旋转总量的弧度：插值时取 t·Theta。</summary>
        public float Theta;

        /// <summary>缩放总量的自然对数：插值时取 exp(t·LnSigma)，即对数线性。</summary>
        public float LnSigma;

        public bool Closed;
    }

    /// <summary>
    /// morphicons 形态的图标形变，纯运行时计算（不再依赖预生成帧）。
    ///
    /// 管线与 morphicons 一致：
    /// ① 每个子路径按弧长等距重采样 64 点；闭合路径再搜一遍起点，取形变代价最小的那个；
    /// ② 子路径两两按 2D Procrustes 的残差 + 0.05·|θ|/π 代价贪心配对，数量不等时多出来的
    ///    「从最近的子路径上分出来」（复用同一个伙伴，代价矩阵里挑最小）；
    /// ③ 逐点插值 P(t) = c(t) + σ^t·R(t·θ)·[(1−t)·a_i + t·b̃_i]：
    ///    平移线性、旋转角度线性、缩放对数线性，t 由 spring（snappy k=420 c=30）驱动。
    ///
    /// 每帧只做「插值 64×n 个点 + 一次 DrawPath」，路径对象复用、不分配；
    /// 形变计划按 (起点, 终点) 缓存，图标只有个位数，第一次用到时算一次。
    /// </summary>
    internal static class AwMorph
    {
        /// <summary>每个子路径的采样点数（与 morphicons 一致）。</summary>
        public const int Samples = 64;

        // 起点搜索用的粗采样步长与缩放夹取范围：
        // 退化子路径（半径≈0 的点）做 Procrustes 会得到荒谬的 σ，不夹会炸成一片。
        private const int CoarseStride = 8;
        private const float SigmaMin = 0.2f;
        private const float SigmaMax = 5f;

        /// <summary>把一个 SKPath 的所有轮廓按弧长等距重采样后追加到 output。</summary>
        public static void SampleContours(SKPath path, List<AwMorphSub> output)
        {
            using var measure = new SKPathMeasure(path, false);
            do
            {
                float len = measure.Length;
                if (len < 1e-4f) continue;   // 纯 moveTo，没有可画的长度

                var sub = new AwMorphSub { Length = len, Closed = measure.IsClosed };
                float cx = 0f, cy = 0f;
                for (int i = 0; i < Samples; i++)
                {
                    measure.GetPositionAndTangent(len * i / Samples, out var p, out _);
                    sub.X[i] = p.X;
                    sub.Y[i] = p.Y;
                    cx += p.X;
                    cy += p.Y;
                }
                sub.Cx = cx / Samples;
                sub.Cy = cy / Samples;
                output.Add(sub);
            } while (measure.NextContour());
        }

        private static readonly Dictionary<(AwMorphIcon From, AwMorphIcon To), AwMorphPair[]> _plans = new();

        /// <summary>取（并在首次调用时计算）从 from 到 to 的形变计划。</summary>
        public static AwMorphPair[] Plan(AwMorphIcon from, AwMorphIcon to)
        {
            var key = (from, to);
            if (_plans.TryGetValue(key, out var plan)) return plan;
            plan = Build(from, to);
            _plans[key] = plan;
            return plan;
        }

        private struct Fit
        {
            public int Shift;
            public float Theta;
            public float Sigma;
            public float Residual;
        }

        /// <summary>把两个子路径配成一对：闭合路径先搜一遍起点，再按最优起点做一次精确对齐。</summary>
        private static Fit FitPair(AwMorphSub a, AwMorphSub b)
        {
            int shifts = b.Closed ? Samples : 1;
            int bestShift = 0;
            float bestCost = float.MaxValue;
            for (int s = 0; s < shifts; s++)
            {
                Procrustes(a, b, s, CoarseStride, out float theta, out float sigma, out float residual);
                float cost = residual + 0.05f * MathF.Abs(theta) / MathF.PI;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestShift = s;
                }
            }
            Procrustes(a, b, bestShift, 1, out float th, out float sg, out float res);
            return new Fit { Shift = bestShift, Theta = th, Sigma = sg, Residual = res };
        }

        /// <summary>
        /// 2D Procrustes：求把 b 整体旋转 θ、缩放 σ 后与 a 最贴合的变换，返回贴合残差。
        /// stride &gt; 1 时只取隔点采样，用于起步点的粗筛。
        /// </summary>
        private static void Procrustes(AwMorphSub a, AwMorphSub b, int shift, int stride,
            out float theta, out float sigma, out float residual)
        {
            int count = 0;
            float ax = 0f, ay = 0f, bx = 0f, by = 0f;
            for (int i = 0; i < Samples; i += stride)
            {
                int j = (i + shift) % Samples;
                ax += a.X[i]; ay += a.Y[i];
                bx += b.X[j]; by += b.Y[j];
                count++;
            }
            ax /= count; ay /= count; bx /= count; by /= count;

            float dot = 0f, cross = 0f, normA = 0f, normB = 0f;
            for (int i = 0; i < Samples; i += stride)
            {
                int j = (i + shift) % Samples;
                float px = a.X[i] - ax, py = a.Y[i] - ay;
                float qx = b.X[j] - bx, qy = b.Y[j] - by;
                dot += px * qx + py * qy;
                cross += px * qy - py * qx;
                normA += px * px + py * py;
                normB += qx * qx + qy * qy;
            }

            theta = MathF.Atan2(cross, dot);
            sigma = normA > 1e-6f && normB > 1e-6f
                ? Math.Clamp(MathF.Sqrt(normA / normB), SigmaMin, SigmaMax)
                : 1f;

            float cos = MathF.Cos(theta), sin = MathF.Sin(theta);
            float sum = 0f;
            for (int i = 0; i < Samples; i += stride)
            {
                int j = (i + shift) % Samples;
                float px = a.X[i] - ax, py = a.Y[i] - ay;
                float qx = b.X[j] - bx, qy = b.Y[j] - by;
                float rx = cos * qx - sin * qy;
                float ry = sin * qx + cos * qy;
                float dx = sigma * rx - px, dy = sigma * ry - py;
                sum += MathF.Sqrt(dx * dx + dy * dy);
            }
            residual = sum / count;
        }

        /// <summary>子路径配对：先贪心取全局代价最小的一对，剩下的再从已配对子路径上「分出来」。</summary>
        private static AwMorphPair[] Build(AwMorphIcon from, AwMorphIcon to)
        {
            var a = from.Subs;
            var b = to.Subs;
            int na = a.Length, nb = b.Length;
            if (na == 0 || nb == 0) return Array.Empty<AwMorphPair>();

            var fits = new Fit[na, nb];
            var cost = new float[na, nb];
            var order = new List<(float Cost, int A, int B)>(na * nb);
            for (int i = 0; i < na; i++)
            {
                for (int j = 0; j < nb; j++)
                {
                    var fit = FitPair(a[i], b[j]);
                    fits[i, j] = fit;
                    cost[i, j] = fit.Residual + 0.05f * MathF.Abs(fit.Theta) / MathF.PI;
                    order.Add((cost[i, j], i, j));
                }
            }
            order.Sort(static (p, q) => p.Cost.CompareTo(q.Cost));

            var usedA = new bool[na];
            var usedB = new bool[nb];
            var chosen = new List<(int A, int B)>(Math.Max(na, nb));
            int want = Math.Min(na, nb);
            foreach (var c in order)
            {
                if (usedA[c.A] || usedB[c.B]) continue;
                usedA[c.A] = true;
                usedB[c.B] = true;
                chosen.Add((c.A, c.B));
                if (chosen.Count == want) break;
            }

            // 多出来的源子路径：收缩进最像的已配对目标子路径。
            for (int i = 0; i < na; i++)
            {
                if (usedA[i]) continue;
                int bestJ = 0;
                float best = float.MaxValue;
                for (int j = 0; j < nb; j++)
                {
                    if (!usedB[j]) continue;
                    if (cost[i, j] < best) { best = cost[i, j]; bestJ = j; }
                }
                chosen.Add((i, bestJ));
            }
            // 多出来的目标子路径：从最像的已配对源子路径上长出来。
            for (int j = 0; j < nb; j++)
            {
                if (usedB[j]) continue;
                int bestI = 0;
                float best = float.MaxValue;
                for (int i = 0; i < na; i++)
                {
                    if (!usedA[i]) continue;
                    if (cost[i, j] < best) { best = cost[i, j]; bestI = i; }
                }
                chosen.Add((bestI, j));
            }

            var pairs = new AwMorphPair[chosen.Count];
            for (int k = 0; k < chosen.Count; k++)
                pairs[k] = MakePair(a[chosen[k].A], b[chosen[k].B], fits[chosen[k].A, chosen[k].B]);
            return pairs;
        }

        /// <summary>把一对子路径展开成可直接插值的点表（目标点先反变换回起点坐标系）。</summary>
        private static AwMorphPair MakePair(AwMorphSub a, AwMorphSub b, in Fit fit)
        {
            var pair = new AwMorphPair
            {
                Acx = a.Cx,
                Acy = a.Cy,
                Bcx = b.Cx,
                Bcy = b.Cy,
                Theta = fit.Theta,
                LnSigma = MathF.Log(fit.Sigma),
                Closed = a.Closed || b.Closed
            };

            float cos = MathF.Cos(fit.Theta), sin = MathF.Sin(fit.Theta);
            float inv = 1f / fit.Sigma;
            for (int i = 0; i < Samples; i++)
            {
                int j = (i + fit.Shift) % Samples;
                float px = a.X[i] - a.Cx, py = a.Y[i] - a.Cy;
                float qx = b.X[j] - b.Cx, qy = b.Y[j] - b.Cy;
                pair.AX[i] = px;
                pair.AY[i] = py;
                // 目标点先按 R(−θ)/σ 拉回起点的「未变换」坐标系：
                // t=1 时整体变换 σ·R(θ) 再把它原样还回去，所以终点严格等于目标图标。
                pair.BX[i] = (cos * qx + sin * qy) * inv;
                pair.BY[i] = (-sin * qx + cos * qy) * inv;
            }
            return pair;
        }

        /// <summary>按进度 t∈[0,1] 把整份形变计划生成成一条路径（原地复用，不分配）。</summary>
        public static void BuildPath(SKPath path, AwMorphPair[] pairs, float t)
        {
            path.Rewind();
            for (int k = 0; k < pairs.Length; k++)
            {
                var p = pairs[k];
                float sigma = MathF.Exp(p.LnSigma * t);
                float angle = p.Theta * t;
                float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
                float cx = p.Acx + (p.Bcx - p.Acx) * t;
                float cy = p.Acy + (p.Bcy - p.Acy) * t;

                for (int i = 0; i < Samples; i++)
                {
                    float rx = p.AX[i] + (p.BX[i] - p.AX[i]) * t;
                    float ry = p.AY[i] + (p.BY[i] - p.AY[i]) * t;
                    float x = cx + sigma * (cos * rx - sin * ry);
                    float y = cy + sigma * (sin * rx + cos * ry);
                    if (i == 0) path.MoveTo(x, y);
                    else path.LineTo(x, y);
                }
                if (p.Closed) path.Close();
            }
        }
    }
}
