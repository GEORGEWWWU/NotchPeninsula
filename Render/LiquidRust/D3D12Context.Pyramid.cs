using System.Runtime.InteropServices;

namespace NotchPeninsula
{
    // liquid-rust 的模糊金字塔：pyramid.wgsl 的多级下采样。
    //
    // 原版结构（renderer.rs / Pyramid）：
    //   · 纹理尺寸 = content 的 ceil(1/2)，格式 Rgba16Float，mip 层数 = clamp(ilog2(minSide)-3, 1, 7)
    //   · 第 0 层用 fs_down_first 从 content 采样，额外把 alpha 写成 E[lum²]（供阴影自适应）
    //   · 第 i 层用 fs_down 从第 i-1 层采样
    //   · 全部是 13-tap Jimenez 下采样，权重 1/2 · 1/4 · 1/8 分布在角/边/中
    // 玻璃着色器的 frost() 就是从这里按 B-spline 取色，所以没有金字塔 = 玻璃内部只能是纯色。
    internal static unsafe partial class D3D12Context
    {
        /// <summary>
        /// 金字塔管线专用 root signature：
        ///   [0] 描述符表 t0（单个 SRV：待下采样的源）
        ///   static sampler s0（Linear/Linear + Clamp，与原版 wgpu 默认一致）
        /// 比玻璃的少一个 b0 常量 —— pyramid.wgsl 没有任何 uniform。
        /// </summary>
        public static IntPtr CreatePyramidRootSignature()
        {
            if (!_inited) return IntPtr.Zero;

            var ranges = stackalloc DescriptorRange[1];
            ranges[0] = new DescriptorRange
            {
                RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
                NumDescriptors = 1,
                BaseShaderRegister = 0,
                RegisterSpace = 0,
                OffsetInDescriptorsFromTableStart = 0,
            };

            var parameters = stackalloc RootParameter[1];
            parameters[0] = new RootParameter
            {
                ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
                Union = new RootParameterUnion
                {
                    DescriptorTable = new DescriptorTable { NumDescriptorRanges = 1, DescriptorRanges = (IntPtr)ranges },
                },
                ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL,
            };

            var samplers = stackalloc StaticSamplerDesc[1];
            samplers[0] = new StaticSamplerDesc
            {
                Filter = D3D12_FILTER_MIN_MAG_LINEAR_MIP_POINT,
                AddressU = D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
                AddressV = D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
                AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP,
                MipLODBias = 0f,
                MaxAnisotropy = 1,
                ComparisonFunc = D3D12_COMPARISON_FUNC_NEVER,
                BorderColor = D3D12_STATIC_BORDER_COLOR_TRANSPARENT_BLACK,
                MinLOD = 0f,
                MaxLOD = 32f,
                ShaderRegister = 0,
                RegisterSpace = 0,
                ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL,
            };

            return BuildRootSignature(parameters, 1, samplers, 1);
        }

        /// <summary>玻璃 pass 用到的「全部 mip」可读状态。</summary>
        private const int PyramidSrvState = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;

        /// <summary>
        /// 多级模糊金字塔。生命周期：Create → AttachContent → Build（每帧或内容变化时）→ 玻璃 pass 读。
        /// </summary>
        public sealed class Pyramid : IDisposable
        {
            /// <summary>金字塔纹理（RGBA16F，多 mip）。</summary>
            public IntPtr Texture { get; private set; }

            /// <summary>mip0 尺寸 = ceil(content 尺寸 / 2)。</summary>
            public int Width { get; private set; }
            public int Height { get; private set; }

            /// <summary>层数，等于 globals.misc.y（frost 的 top 直接用它）。</summary>
            public int Levels { get; private set; }

            public int[] MipWidths { get; private set; } = Array.Empty<int>();
            public int[] MipHeights { get; private set; } = Array.Empty<int>();

            private IntPtr _srvHeap;
            private IntPtr _rtvHeap;
            private CpuDescriptorHandle _srvCpu;
            private GpuDescriptorHandle _srvGpu;
            private CpuDescriptorHandle _rtvCpu;
            private bool _contentAttached;

            private Pyramid() { }

            /// <summary>
            /// 按原版规则算层数：minSide = min(contentW, contentH)（下限 2），levels = clamp(ilog2(minSide) - 3, 1, 7)。
            /// 注意 minSide 取的是 content 的短边，不是金字塔纹理的短边 —— 差一层就会让 frost 的 top 偏移。
            /// </summary>
            public static int LevelsFor(int contentW, int contentH)
            {
                int minSide = Math.Max(2, Math.Min(contentW, contentH));
                int log2 = 0;
                while ((minSide >> (log2 + 1)) > 0) log2++;
                return Math.Clamp(log2 - 3, 1, 7);
            }

            public static Pyramid? Create(int contentW, int contentH)
            {
                if (!_inited || contentW <= 0 || contentH <= 0) return null;

                var p = new Pyramid
                {
                    Width = Math.Max(1, (contentW + 1) / 2),
                    Height = Math.Max(1, (contentH + 1) / 2),
                    Levels = LevelsFor(contentW, contentH),
                };
                p.MipWidths = new int[p.Levels];
                p.MipHeights = new int[p.Levels];
                for (int i = 0; i < p.Levels; i++)
                {
                    p.MipWidths[i] = Math.Max(1, p.Width >> i);
                    p.MipHeights[i] = Math.Max(1, p.Height >> i);
                }

                // 初始即「可读」状态，之后每次 Build 都是 可读 → RT → 可读，状态机只有这一种，不用额外记录。
                p.Texture = CreateTexture2D(p.Width, p.Height, DXGI_FORMAT_R16G16B16A16_FLOAT,
                    D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET, PyramidSrvState, (uint)p.Levels);
                if (p.Texture == IntPtr.Zero) { DebugState = "D3D12: 金字塔纹理创建失败 / " + DebugState; return null; }

                // SRV 槽位：0 = content，1..Levels = 各 mip 单层视图
                p._srvHeap = CreateSrvHeap((uint)(p.Levels + 1), out p._srvCpu, out p._srvGpu);
                if (p._srvHeap == IntPtr.Zero) { p.Dispose(); DebugState = "D3D12: 金字塔 SRV 堆失败"; return null; }
                for (int i = 0; i < p.Levels; i++)
                {
                    CreateSrvTexture2D(p.Texture, DXGI_FORMAT_R16G16B16A16_FLOAT, 1, OffsetSrv(p._srvCpu, (uint)(i + 1)),
                        (uint)i);
                }

                p._rtvHeap = CreateRtvHeap((uint)p.Levels, out p._rtvCpu);
                if (p._rtvHeap == IntPtr.Zero) { p.Dispose(); DebugState = "D3D12: 金字塔 RTV 堆失败"; return null; }
                for (int i = 0; i < p.Levels; i++)
                {
                    CreateRtvForMip(p.Texture, DXGI_FORMAT_R16G16B16A16_FLOAT, (uint)i, OffsetRtv(p._rtvCpu, (uint)i));
                }

                return p;
            }

            /// <summary>
            /// 绑定下采样的源纹理。format 参与采样解释：content 是 sRGB 就必须传 _SRGB 格式，
            /// 否则 shader 拿到的不是线性值，整条链路会偏暗。
            /// </summary>
            public bool AttachContent(IntPtr content, int contentFormat)
            {
                if (content == IntPtr.Zero) return false;
                CreateSrvTexture2D(content, contentFormat, 1, _srvCpu);
                _contentAttached = true;
                return true;
            }

            /// <summary>把金字塔纹理作为「全部 mip」的 SRV 写进玻璃 pass 的 t3 槽。</summary>
            public void CreateGlassSrv(CpuDescriptorHandle handle)
                => CreateSrvTexture2D(Texture, DXGI_FORMAT_R16G16B16A16_FLOAT, (uint)Levels, handle);

            /// <summary>
            /// 逐层下采样。必须在 AttachContent 之后调用。
            /// 视口用正高度：实测 D3D12 下 vs_full 插值出来的 v 在本机就是「首行 0、末行 1」，
            /// 与 content 纹理的行序一致，直接采样即为正立；不要额外翻 v，也不要用负高度视口
            /// （两者叠加等价于不翻，曾因此让 mip0 上下颠倒且数值看起来完全一样）。
            /// </summary>
            public bool Build(IntPtr rootSig, IntPtr psoFirst, IntPtr psoDown)
            {
                if (!_inited || Texture == IntPtr.Zero || !_contentAttached) return false;
                if (rootSig == IntPtr.Zero || psoFirst == IntPtr.Zero || psoDown == IntPtr.Zero) return false;

                if (!BeginRecording()) return false;

                IntPtr heap = _srvHeap;
                List_SetDescriptorHeaps(_list, 1, &heap);
                List_SetGraphicsRootSignature(_list, rootSig);
                List_IASetPrimitiveTopology(_list, D3D12_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

                for (int i = 0; i < Levels; i++)
                {
                    int mw = MipWidths[i], mh = MipHeights[i];

                    Transition(Texture, PyramidSrvState, D3D12_RESOURCE_STATE_RENDER_TARGET, (uint)i);

                    var rtv = OffsetRtv(_rtvCpu, (uint)i);
                    List_OMSetRenderTargets(_list, 1, &rtv, 0, null);

                    // 正高度视口。uv 方向已在 SrgbPyramidTest 里用「输出 uv 当颜色」实测，
                    // 首行 v≈0，直接采 content 即正立。
                    var vp = new Viewport
                    {
                        TopLeftX = 0,
                        TopLeftY = 0,
                        Width = mw,
                        Height = mh,
                        MinDepth = 0f,
                        MaxDepth = 1f,
                    };
                    List_RSSetViewports(_list, 1, &vp);
                    var sc = new Rect { Left = 0, Top = 0, Right = mw, Bottom = mh };
                    List_RSSetScissorRects(_list, 1, &sc);

                    List_SetPipelineState(_list, i == 0 ? psoFirst : psoDown);

                    // 第 0 层读 content（槽 0）；第 i 层读第 i-1 层（槽 i）
                    var table = i == 0 ? _srvGpu : OffsetSrvGpu(_srvGpu, (uint)i);
                    List_SetGraphicsRootDescriptorTable(_list, 0, table);

                    List_DrawInstanced(_list, 3, 1, 0, 0);

                    Transition(Texture, D3D12_RESOURCE_STATE_RENDER_TARGET, PyramidSrvState, (uint)i);
                }

                return EndRecordingAndWait();
            }

            /// <summary>
            /// 回读某一层（RGBA16F，每像素 8 字节）。仅供离线比对，运行时不用。
            /// </summary>
            public bool ReadMip(int mip, byte* dst, int dstPitch)
            {
                if (!_inited || Texture == IntPtr.Zero || mip < 0 || mip >= Levels || dst == null) return false;

                var texDesc = ResourceDesc.Texture2D(Width, Height, DXGI_FORMAT_R16G16B16A16_FLOAT,
                    D3D12_RESOURCE_FLAG_NONE, (uint)Levels);
                uint rowPitch = 0, numRows = 0;
                ulong total = 0;
                Device_GetCopyableFootprints(_device, &texDesc, (uint)mip, 1, 0, null, &numRows, &rowPitch, &total);
                if (rowPitch == 0 || numRows == 0 || total == 0)
                {
                    DebugState = $"D3D12: 金字塔 mip{mip} footprints 为空";
                    return false;
                }
                // 与 CreateReadbackBuffer 同一条规则：小尺寸下行距可能不足 256，必须补齐，否则拷贝非法
                uint aligned = (uint)((rowPitch + TEXTURE_DATA_PITCH_ALIGNMENT - 1) & ~(TEXTURE_DATA_PITCH_ALIGNMENT - 1));
                ulong need = (ulong)aligned * numRows;
                if (need > total) total = need;
                rowPitch = aligned;

                var hp = new HeapProperties { Type = D3D12_HEAP_TYPE_READBACK };
                var bd = ResourceDesc.Buffer(total);
                int hr = Device_CreateCommittedResource(_device, &hp, D3D12_HEAP_FLAG_NONE, &bd,
                    D3D12_RESOURCE_STATE_COPY_DEST, null, IID_ID3D12Resource, out IntPtr rb);
                if (hr < 0 || rb == IntPtr.Zero)
                {
                    DebugState = $"D3D12: 金字塔回读缓冲失败 hr=0x{hr:X8}";
                    return false;
                }

                try
                {
                    if (!BeginRecording()) return false;
                    Transition(Texture, PyramidSrvState, D3D12_RESOURCE_STATE_COPY_SOURCE, (uint)mip);
                    CopyTextureToBuffer(rb, Texture, MipWidths[mip], MipHeights[mip],
                        DXGI_FORMAT_R16G16B16A16_FLOAT, rowPitch, (uint)mip);
                    Transition(Texture, D3D12_RESOURCE_STATE_COPY_SOURCE, PyramidSrvState, (uint)mip);
                    if (!EndRecordingAndWait()) return false;

                    if (!ReadbackBuffer(rb, MipWidths[mip], MipHeights[mip], rowPitch, numRows, dst, dstPitch, 8))
                    {
                        DebugState = "D3D12: 金字塔回读失败";
                        return false;
                    }
                    return true;
                }
                finally
                {
                    Marshal.Release(rb);
                }
            }

            public void Dispose()
            {
                if (_rtvHeap != IntPtr.Zero) { Marshal.Release(_rtvHeap); _rtvHeap = IntPtr.Zero; }
                if (_srvHeap != IntPtr.Zero) { Marshal.Release(_srvHeap); _srvHeap = IntPtr.Zero; }
                if (Texture != IntPtr.Zero) { Marshal.Release(Texture); Texture = IntPtr.Zero; }
                _contentAttached = false;
            }
        }
    }
}
