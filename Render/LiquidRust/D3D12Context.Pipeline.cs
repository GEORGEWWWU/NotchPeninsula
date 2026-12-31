using System.Runtime.InteropServices;

namespace NotchPeninsula
{
    // 管线层：root signature、PSO、描述符堆、绑定与绘制。
    //
    // 与 D3D12Context.cs 的分工：那边只负责设备/队列/围栏/资源这些「对象生命周期」，
    // 这边负责「一次玻璃绘制需要的全部状态」。
    //
    // 绑定布局来自 naga 生成的 HLSL（glass_net.hlsl），不要凭空设计：
    //   b0  globals        —— 16 个 32bit 值（viewport/misc/light/touch 各 float4），走 root constants
    //   t0  shapes         —— ByteAddressBuffer，每项 64 字节
    //   t1  groups         —— ByteAddressBuffer，每项 48 字节
    //   t2  src            —— Texture2D<float4>，背景内容
    //   t3  pyr            —— Texture2D<float4>，模糊金字塔顶层
    //   t4  materials      —— ByteAddressBuffer，每项 144 字节
    //   s0  sampler        —— Linear/Linear + ClampToEdge
    // t0..t4 连续，所以用一张 5 槽的描述符表；sampler 用 static sampler 省掉一个堆。
    //
    // 枚举值全部取自 windows crate（winmd 生成，与 SDK 头文件同源），
    // 其中有几个反直觉，写死前务必再核：
    //   D3D12_BLEND_ZERO = 1（不是 0）、D3D12_BLEND_ONE = 2（不是 1）
    //   D3D12_TEXTURE_ADDRESS_MODE_WRAP = 1、CLAMP = 3（1/2/3 依次是 WRAP/MIRROR/CLAMP）
    //   D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP = 5（4 是 TRIANGLELIST）
    internal static unsafe partial class D3D12Context
    {
        // ---- 枚举 ----
        private const int D3D12_HEAP_TYPE_UPLOAD = 2;
        private const int D3D12_RESOURCE_STATE_COMMON = 0;
        private const int D3D12_RESOURCE_STATE_GENERIC_READ = 2755;
        private const int D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE = 64;
        private const int D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE = 128;

        private const int D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV = 0;
        private const int D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE = 1;

        private const int D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE = 0;
        private const int D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS = 1;
        private const int D3D12_DESCRIPTOR_RANGE_TYPE_SRV = 0;
        private const int D3D12_SHADER_VISIBILITY_ALL = 0;
        private const int D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT = 1;

        private const int D3D12_SRV_DIMENSION_BUFFER = 1;
        private const int D3D12_SRV_DIMENSION_TEXTURE2D = 4;
        /// <summary>D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING = ENCODE(0,1,2,3) = 0x1688。</summary>
        private const uint D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING = 0x1688;

        private const int D3D12_FILTER_MIN_MAG_LINEAR_MIP_POINT = 20;
        private const int D3D12_TEXTURE_ADDRESS_MODE_CLAMP = 3;
        private const int D3D12_COMPARISON_FUNC_NEVER = 1;
        private const int D3D12_COMPARISON_FUNC_ALWAYS = 8;
        private const int D3D12_STATIC_BORDER_COLOR_TRANSPARENT_BLACK = 0;

        private const int D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE = 3;
        private const int D3D12_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP = 5;
        private const int D3D12_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;

        private const int D3D12_BLEND_ZERO = 1;
        private const int D3D12_BLEND_ONE = 2;
        private const int D3D12_BLEND_INV_SRC_ALPHA = 6;
        private const int D3D12_BLEND_OP_ADD = 1;
        private const int D3D12_FILL_MODE_SOLID = 3;
        private const int D3D12_CULL_MODE_NONE = 1;
        private const int D3D12_DEPTH_WRITE_MASK_ZERO = 0;
        private const uint D3D12_COLOR_WRITE_ENABLE_ALL = 0xF;

        /// <summary>D3D_ROOT_SIGNATURE_VERSION_1。</summary>
        private const int D3D_ROOT_SIGNATURE_VERSION_1 = 1;

        // ================= 结构体 =================

        [StructLayout(LayoutKind.Sequential)]
        public struct DescriptorTable
        {
            public uint NumDescriptorRanges;
            public IntPtr DescriptorRanges;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DescriptorRange
        {
            public int RangeType;
            public uint NumDescriptors;
            public uint BaseShaderRegister;
            public uint RegisterSpace;
            public uint OffsetInDescriptorsFromTableStart;
        }

        /// <summary>D3D12_ROOT_PARAMETER 的匿名 union；最大成员是 DescriptorTable（16B，8 字节对齐）。</summary>
        [StructLayout(LayoutKind.Explicit)]
        public struct RootParameterUnion
        {
            [FieldOffset(0)] public DescriptorTable DescriptorTable;
            [FieldOffset(0)] public uint ShaderRegister;
            [FieldOffset(4)] public uint RegisterSpace;
            [FieldOffset(8)] public uint Num32BitValues;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RootParameter
        {
            public int ParameterType;
            public RootParameterUnion Union;
            public int ShaderVisibility;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RootSignatureDesc
        {
            public uint NumParameters;
            public IntPtr Parameters;
            public uint NumStaticSamplers;
            public IntPtr StaticSamplers;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct StaticSamplerDesc
        {
            public int Filter;
            public int AddressU;
            public int AddressV;
            public int AddressW;
            public float MipLODBias;
            public uint MaxAnisotropy;
            public int ComparisonFunc;
            public int BorderColor;
            public float MinLOD;
            public float MaxLOD;
            public uint ShaderRegister;
            public uint RegisterSpace;
            public int ShaderVisibility;
        }

        /// <summary>D3D12_SHADER_RESOURCE_VIEW_DESC 的匿名 union。</summary>
        [StructLayout(LayoutKind.Explicit)]
        public struct SrvUnion
        {
            [FieldOffset(0)] public ulong FirstElement;
            [FieldOffset(8)] public uint NumElements;
            [FieldOffset(12)] public uint StructureByteStride;
            [FieldOffset(16)] public uint Flags;

            [FieldOffset(0)] public uint MostDetailedMip;
            [FieldOffset(4)] public uint MipLevels;
            [FieldOffset(8)] public uint PlaneSlice;
            [FieldOffset(12)] public float ResourceMinLODClamp;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ShaderResourceViewDesc
        {
            public int Format;
            public int ViewDimension;
            public uint Shader4ComponentMapping;
            public SrvUnion Union;
        }

        /// <summary>
        /// D3D12_RENDER_TARGET_VIEW_DESC 的匿名 union。
        /// 最大成员是 D3D12_TEX1D_ARRAY_RTV / TEX3D_RTV，都是 12 字节，所以 union 尺寸是 12，整个 desc 是 20。
        /// 金字塔按 mip 建 RTV 只用到 Texture2D 分支（MipSlice）。
        /// </summary>
        [StructLayout(LayoutKind.Explicit, Size = 12)]
        public struct RtvUnion
        {
            [FieldOffset(0)] public uint MipSlice;
            [FieldOffset(4)] public uint FirstArraySlice;
            [FieldOffset(8)] public uint ArraySize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RenderTargetViewDesc
        {
            public int Format;
            public int ViewDimension;
            public RtvUnion Union;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ShaderBytecode
        {
            public IntPtr Bytecode;
            public UIntPtr Length;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct StreamOutputDesc
        {
            public IntPtr Declaration;
            public uint NumEntries;
            public IntPtr BufferStrides;
            public uint NumStrides;
            public uint RasterizedStream;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RenderTargetBlendDesc
        {
            public int BlendEnable;
            public int LogicOpEnable;
            public int SrcBlend;
            public int DestBlend;
            public int BlendOp;
            public int SrcBlendAlpha;
            public int DestBlendAlpha;
            public int BlendOpAlpha;
            public int LogicOp;
            public byte RenderTargetWriteMask;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BlendDesc
        {
            public int AlphaToCoverageEnable;
            public int IndependentBlendEnable;
            public RenderTargetBlendDesc RT0;
            public RenderTargetBlendDesc RT1;
            public RenderTargetBlendDesc RT2;
            public RenderTargetBlendDesc RT3;
            public RenderTargetBlendDesc RT4;
            public RenderTargetBlendDesc RT5;
            public RenderTargetBlendDesc RT6;
            public RenderTargetBlendDesc RT7;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RasterizerDesc
        {
            public int FillMode;
            public int CullMode;
            public int FrontCounterClockwise;
            public int DepthBias;
            public float DepthBiasClamp;
            public float SlopeScaledDepthBias;
            public int DepthClipEnable;
            public int MultisampleEnable;
            public int AntialiasedLineEnable;
            public uint ForcedSampleCount;
            public int ConservativeRaster;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DepthStencilOpDesc
        {
            public int StencilFailOp;
            public int StencilDepthFailOp;
            public int StencilPassOp;
            public int StencilFunc;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DepthStencilDesc
        {
            public int DepthEnable;
            public int DepthWriteMask;
            public int DepthFunc;
            public int StencilEnable;
            public byte StencilReadMask;
            public byte StencilWriteMask;
            public DepthStencilOpDesc FrontFace;
            public DepthStencilOpDesc BackFace;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct InputLayoutDesc
        {
            public IntPtr Elements;
            public uint NumElements;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct CachedPipelineState
        {
            public IntPtr Blob;
            public UIntPtr BlobSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct GraphicsPipelineStateDesc
        {
            public IntPtr RootSignature;
            public ShaderBytecode VS;
            public ShaderBytecode PS;
            public ShaderBytecode DS;
            public ShaderBytecode HS;
            public ShaderBytecode GS;
            public StreamOutputDesc StreamOutput;
            public BlendDesc BlendState;
            public uint SampleMask;
            public RasterizerDesc RasterizerState;
            public DepthStencilDesc DepthStencilState;
            public InputLayoutDesc InputLayout;
            public int IBStripCutValue;
            public int PrimitiveTopologyType;
            public uint NumRenderTargets;
            public int RTVFormat0;
            public int RTVFormat1;
            public int RTVFormat2;
            public int RTVFormat3;
            public int RTVFormat4;
            public int RTVFormat5;
            public int RTVFormat6;
            public int RTVFormat7;
            public int DSVFormat;
            public SampleDesc SampleDesc;
            public uint NodeMask;
            public CachedPipelineState CachedPSO;
            public int Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Viewport
        {
            public float TopLeftX;
            public float TopLeftY;
            public float Width;
            public float Height;
            public float MinDepth;
            public float MaxDepth;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        // ================= vtable =================
        // 索引 = 继承链前缀 + 接口自身序号。
        //   ID3D12Device             前缀 7（IUnknown 3 + ID3D12Object 4）
        //   ID3D12GraphicsCommandList 前缀 9（IUnknown 3 + Object 4 + DeviceChild 1 + CommandList 1）
        // 已用运行时实测反校：CreateFence=36、CreateCommittedResource=27、Close=9、ResourceBarrier=26、
        // OMSetRenderTargets=46、ClearRenderTargetView=48 全部吻合。

        // ---- ID3D12Device ----
        private static int Device_CreateGraphicsPipelineState(IntPtr dev, GraphicsPipelineStateDesc* desc, in Guid iid, out IntPtr pso)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* pp = &pso)
                return ((delegate* unmanaged<IntPtr, GraphicsPipelineStateDesc*, Guid*, IntPtr*, int>)Slot(dev, 10))(dev, desc, pi, pp);
        }

        private static void Device_CreateShaderResourceView(IntPtr dev, IntPtr resource, ShaderResourceViewDesc* desc, CpuDescriptorHandle handle)
            => ((delegate* unmanaged<IntPtr, IntPtr, ShaderResourceViewDesc*, CpuDescriptorHandle, void>)Slot(dev, 18))(dev, resource, desc, handle);

        // ---- ID3D12GraphicsCommandList ----
        private static void List_DrawInstanced(IntPtr list, uint vertexPerInstance, uint instanceCount, uint startVertex, uint startInstance)
            => ((delegate* unmanaged<IntPtr, uint, uint, uint, uint, void>)Slot(list, 12))(list, vertexPerInstance, instanceCount, startVertex, startInstance);

        private static void List_IASetPrimitiveTopology(IntPtr list, int topology)
            => ((delegate* unmanaged<IntPtr, int, void>)Slot(list, 20))(list, topology);

        private static void List_RSSetViewports(IntPtr list, uint count, Viewport* viewports)
            => ((delegate* unmanaged<IntPtr, uint, Viewport*, void>)Slot(list, 21))(list, count, viewports);

        private static void List_RSSetScissorRects(IntPtr list, uint count, Rect* rects)
            => ((delegate* unmanaged<IntPtr, uint, Rect*, void>)Slot(list, 22))(list, count, rects);

        private static void List_SetPipelineState(IntPtr list, IntPtr pso)
            => ((delegate* unmanaged<IntPtr, IntPtr, void>)Slot(list, 25))(list, pso);

        private static void List_SetDescriptorHeaps(IntPtr list, uint count, IntPtr* heaps)
            => ((delegate* unmanaged<IntPtr, uint, IntPtr*, void>)Slot(list, 28))(list, count, heaps);

        private static void List_SetGraphicsRootSignature(IntPtr list, IntPtr rootSig)
            => ((delegate* unmanaged<IntPtr, IntPtr, void>)Slot(list, 30))(list, rootSig);

        private static void List_SetGraphicsRootDescriptorTable(IntPtr list, uint rootParamIndex, GpuDescriptorHandle tableBase)
            => ((delegate* unmanaged<IntPtr, uint, GpuDescriptorHandle, void>)Slot(list, 32))(list, rootParamIndex, tableBase);

        private static void List_SetGraphicsRoot32BitConstants(IntPtr list, uint rootParamIndex, uint num32BitValues, void* data, uint destOffset)
            => ((delegate* unmanaged<IntPtr, uint, uint, void*, uint, void>)Slot(list, 36))(list, rootParamIndex, num32BitValues, data, destOffset);

        // ---- ID3D12DescriptorHeap ----
        private static void Heap_GetGpuHandleForHeapStart(IntPtr heap, GpuDescriptorHandle* handle)
            => ((delegate* unmanaged<IntPtr, GpuDescriptorHandle*, void>)Slot(heap, 10))(heap, handle);

        // ---- ID3DBlob ----
        private static void* Blob_GetBufferPointer(IntPtr blob)
            => ((delegate* unmanaged<IntPtr, void*>)Slot(blob, 3))(blob);

        private static UIntPtr Blob_GetBufferSize(IntPtr blob)
            => ((delegate* unmanaged<IntPtr, UIntPtr>)Slot(blob, 4))(blob);

        // ================= 原生入口 =================

        [DllImport("d3d12.dll", ExactSpelling = true)]
        private static extern int D3D12SerializeRootSignature(RootSignatureDesc* desc, int version, out IntPtr blob, out IntPtr errorBlob);

        // ================= root signature =================

        /// <summary>
        /// 玻璃管线专用 root signature：
        ///   [0] 32bit constants  b0 × 16
        ///   [1] 描述符表         t0..t4（5 个 SRV，连续）
        ///   static sampler       s0（Linear/Linear + Clamp）
        /// sampler 用 static 而非描述符表：驱动创建行为完全一致，但省掉一个采样器堆和一次 SetDescriptorHeaps 顺序约束。
        /// </summary>
        public static IntPtr CreateGlassRootSignature()
        {
            if (!_inited) return IntPtr.Zero;

            var ranges = stackalloc DescriptorRange[1];
            ranges[0] = new DescriptorRange
            {
                RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
                NumDescriptors = 5,
                BaseShaderRegister = 0,
                RegisterSpace = 0,
                OffsetInDescriptorsFromTableStart = 0,
            };

            var parameters = stackalloc RootParameter[2];
            parameters[0] = new RootParameter
            {
                ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS,
                Union = new RootParameterUnion { ShaderRegister = 0, RegisterSpace = 0, Num32BitValues = 16 },
                ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL,
            };
            parameters[1] = new RootParameter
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
                // wgpu SamplerDescriptor 默认：mag=Linear min=Linear mipmap=Nearest。
                // 映射到 D3D12 是 MIN_MAG_LINEAR_MIP_POINT；写成 MIN_MAG_MIP_LINEAR 会让 pyramid 的层间采样变糊。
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

            return BuildRootSignature(parameters, 2, samplers, 1);
        }

        /// <summary>序列化并创建 root signature。参数与采样器由调用方在栈上构造。</summary>
        private static IntPtr BuildRootSignature(RootParameter* parameters, uint numParameters,
            StaticSamplerDesc* samplers, uint numSamplers)
        {
            var desc = new RootSignatureDesc
            {
                NumParameters = numParameters,
                Parameters = (IntPtr)parameters,
                NumStaticSamplers = numSamplers,
                StaticSamplers = (IntPtr)samplers,
                Flags = D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT,
            };

            int hr = D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, out IntPtr blob, out IntPtr err);
            if (hr < 0 || blob == IntPtr.Zero)
            {
                DebugState = $"D3D12: SerializeRootSignature hr=0x{hr:X8} {BlobText(err)}";
                if (err != IntPtr.Zero) Marshal.Release(err);
                return IntPtr.Zero;
            }
            if (err != IntPtr.Zero) Marshal.Release(err);

            try
            {
                hr = Device_CreateRootSignature(_device, 0, (byte*)Blob_GetBufferPointer(blob), Blob_GetBufferSize(blob),
                    IID_ID3D12RootSignature, out IntPtr rootSig);
                if (hr < 0 || rootSig == IntPtr.Zero)
                {
                    DebugState = $"D3D12: CreateRootSignature hr=0x{hr:X8}";
                    return IntPtr.Zero;
                }
                return rootSig;
            }
            finally
            {
                Marshal.Release(blob);
            }
        }

        private static string BlobText(IntPtr blob)
        {
            if (blob == IntPtr.Zero) return "";
            void* p = Blob_GetBufferPointer(blob);
            ulong len = Blob_GetBufferSize(blob).ToUInt64();
            if (p == null || len == 0) return "";
            return Marshal.PtrToStringAnsi((IntPtr)p, (int)Math.Min(len, 2048u)) ?? "";
        }

        // ================= PSO =================

        /// <summary>
        /// 玻璃 PSO：无顶点缓冲（靠 SV_VertexID 生成 quad）、三角带、无深度、premultiplied alpha 混合。
        /// 混合必须与 shader 输出语义匹配 —— fs_glass 返回 vec4(rgb*a, a+dark)，
        /// 所以 RGB 用 ONE / INV_SRC_ALPHA，alpha 也用 ONE / INV_SRC_ALPHA。
        /// </summary>
        public static IntPtr CreateGlassPipeline(IntPtr rootSig, byte[] vs, byte[] ps, int rtvFormat)
            => CreatePipeline(rootSig, vs, ps, rtvFormat, true);

        /// <summary>
        /// 全屏 pass 的通用 PSO：无顶点缓冲（SV_VertexID 生成）、无深度。
        /// 金字塔各层是覆盖写（LoadOp::Load 后整层绘制），原版 pipeline 传 None 混合，
        /// 所以 blend=false 时必须关掉混合，否则会把上一帧内容叠进来。
        /// </summary>
        public static IntPtr CreatePipeline(IntPtr rootSig, byte[] vs, byte[] ps, int rtvFormat, bool blend)
        {
            if (!_inited || rootSig == IntPtr.Zero || vs == null || ps == null) return IntPtr.Zero;
            if (vs.Length == 0 || ps.Length == 0) return IntPtr.Zero;

            fixed (byte* pvs = vs) fixed (byte* pps = ps)
            {
                var desc = new GraphicsPipelineStateDesc
                {
                    RootSignature = rootSig,
                    VS = new ShaderBytecode { Bytecode = (IntPtr)pvs, Length = (UIntPtr)vs.Length },
                    PS = new ShaderBytecode { Bytecode = (IntPtr)pps, Length = (UIntPtr)ps.Length },
                    BlendState = new BlendDesc
                    {
                        AlphaToCoverageEnable = 0,
                        IndependentBlendEnable = 0,
                        RT0 = new RenderTargetBlendDesc
                        {
                            BlendEnable = blend ? 1 : 0,
                            LogicOpEnable = 0,
                            SrcBlend = D3D12_BLEND_ONE,
                            DestBlend = D3D12_BLEND_INV_SRC_ALPHA,
                            BlendOp = D3D12_BLEND_OP_ADD,
                            SrcBlendAlpha = D3D12_BLEND_ONE,
                            DestBlendAlpha = D3D12_BLEND_INV_SRC_ALPHA,
                            BlendOpAlpha = D3D12_BLEND_OP_ADD,
                            LogicOp = 0,
                            RenderTargetWriteMask = (byte)D3D12_COLOR_WRITE_ENABLE_ALL,
                        },
                    },
                    SampleMask = 0xFFFFFFFF,
                    RasterizerState = new RasterizerDesc
                    {
                        FillMode = D3D12_FILL_MODE_SOLID,
                        CullMode = D3D12_CULL_MODE_NONE,
                        FrontCounterClockwise = 0,
                        DepthBias = 0,
                        DepthBiasClamp = 0f,
                        SlopeScaledDepthBias = 0f,
                        DepthClipEnable = 1,
                        MultisampleEnable = 0,
                        AntialiasedLineEnable = 0,
                        ForcedSampleCount = 0,
                        ConservativeRaster = 0,
                    },
                    DepthStencilState = new DepthStencilDesc
                    {
                        DepthEnable = 0,
                        DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ZERO,
                        DepthFunc = D3D12_COMPARISON_FUNC_ALWAYS,
                        StencilEnable = 0,
                        StencilReadMask = 0xFF,
                        StencilWriteMask = 0xFF,
                    },
                    PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE,
                    NumRenderTargets = 1,
                    RTVFormat0 = rtvFormat,
                    DSVFormat = 0,
                    SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
                    NodeMask = 0,
                    Flags = 0,
                };

                int hr = Device_CreateGraphicsPipelineState(_device, &desc, IID_ID3D12PipelineState, out IntPtr pso);
                if (hr < 0 || pso == IntPtr.Zero)
                {
                    DebugState = $"D3D12: CreateGraphicsPipelineState hr=0x{hr:X8}";
                    return IntPtr.Zero;
                }
                return pso;
            }
        }

        // ================= 描述符 =================

        /// <summary>
        /// 建一个 shader-visible 的 CBV/SRV/UAV 堆，返回堆指针以及首槽的 CPU / GPU 句柄。
        /// 玻璃管线只要 5 个 SRV（t0..t4），但堆大小留出余量方便后续加 pyramid 的逐层 SRV。
        /// </summary>
        public static IntPtr CreateSrvHeap(uint count, out CpuDescriptorHandle cpu, out GpuDescriptorHandle gpu)
        {
            cpu = default;
            gpu = default;
            if (!_inited || count == 0) return IntPtr.Zero;

            var hd = new DescriptorHeapDesc
            {
                Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
                NumDescriptors = count,
                Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
                NodeMask = 0,
            };
            if (Device_CreateDescriptorHeap(_device, &hd, IID_ID3D12DescriptorHeap, out IntPtr heap) < 0 || heap == IntPtr.Zero)
            {
                DebugState = "D3D12: CreateSrvHeap 失败";
                return IntPtr.Zero;
            }

            CpuDescriptorHandle c;
            GpuDescriptorHandle g;
            Heap_GetCpuHandleForHeapStart(heap, &c);
            Heap_GetGpuHandleForHeapStart(heap, &g);
            cpu = c;
            gpu = g;
            return heap;
        }

        private static uint SrvIncrementSize()
            => _inited ? Device_GetDescriptorHandleIncrementSize(_device, D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV) : 0u;

        public static CpuDescriptorHandle OffsetSrv(CpuDescriptorHandle handle, uint index)
        {
            uint step = SrvIncrementSize();
            return new CpuDescriptorHandle { Ptr = (UIntPtr)(handle.Ptr.ToUInt64() + (ulong)step * index) };
        }

        public static GpuDescriptorHandle OffsetSrvGpu(GpuDescriptorHandle handle, uint index)
        {
            uint step = SrvIncrementSize();
            return new GpuDescriptorHandle { Ptr = handle.Ptr + (ulong)step * index };
        }

        private const int DXGI_FORMAT_R32_TYPELESS = 39;
        private const uint D3D12_BUFFER_SRV_FLAG_RAW = 1;

        /// <summary>
        /// ByteAddressBuffer（原始 R32 视图）的 SRV：naga 转译的 glass_vs/glass_ps 将 t0/t1/t4 声明为
        /// ByteAddressBuffer（PSV0 = SRVRaw）。D3D12 规范要求 Raw Buffer SRV 必须使用
        /// Format=DXGI_FORMAT_R32_TYPELESS、StructureByteStride=0、Flags=D3D12_BUFFER_SRV_FLAG_RAW、
        /// NumElements=总字节数/4；若写成 StructuredBuffer（Format=UNKNOWN, stride>0, Flags=0），
        /// NVIDIA 等严格遵循 D3D12 规范的驱动会判定描述符非法并读出全 0，导致玻璃 Pass 绘制 0 像素。
        /// </summary>
        public static void CreateSrvBuffer(IntPtr resource, uint numElements, uint stride, CpuDescriptorHandle handle)
        {
            if (!_inited || resource == IntPtr.Zero) return;
            uint totalBytes = stride > 0 ? numElements * stride : numElements * 4;
            uint rawElements = Math.Max(1u, (totalBytes + 3u) / 4u);
            var desc = new ShaderResourceViewDesc
            {
                Format = DXGI_FORMAT_R32_TYPELESS,
                ViewDimension = D3D12_SRV_DIMENSION_BUFFER,
                Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
                Union = new SrvUnion
                {
                    FirstElement = 0,
                    NumElements = rawElements,
                    StructureByteStride = 0,
                    Flags = D3D12_BUFFER_SRV_FLAG_RAW,
                },
            };
            Device_CreateShaderResourceView(_device, resource, &desc, handle);
        }

        /// <summary>Texture2D 的 SRV。mipLevels 传 0xFFFFFFFF 表示「全部 mip」。</summary>
        public static void CreateSrvTexture2D(IntPtr resource, int format, uint mipLevels, CpuDescriptorHandle handle)
            => CreateSrvTexture2D(resource, format, mipLevels, handle, 0);

        /// <summary>同上，可指定起始 mip。金字塔逐层采样必须用单层视图，否则 GetDimensions 拿到的是整链。</summary>
        public static void CreateSrvTexture2D(IntPtr resource, int format, uint mipLevels, CpuDescriptorHandle handle, uint mostDetailedMip)
        {
            if (!_inited || resource == IntPtr.Zero) return;
            var desc = new ShaderResourceViewDesc
            {
                Format = format,
                ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D,
                Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
                Union = new SrvUnion
                {
                    MostDetailedMip = mostDetailedMip,
                    MipLevels = mipLevels,
                    PlaneSlice = 0,
                    ResourceMinLODClamp = 0f,
                },
            };
            Device_CreateShaderResourceView(_device, resource, &desc, handle);
        }

        // ================= UPLOAD 缓冲 =================

        /// <summary>
        /// 建一个 UPLOAD 堆缓冲并长期映射，返回资源指针；mapped 非空时可直接写。
        /// 调用方负责 Unmap（或保持映射到 Release 前，UPLOAD 堆允许长期映射）。
        /// </summary>
        public static IntPtr CreateUploadBuffer(uint bytes, void** mapped)
        {
            if (mapped != null) *mapped = null;
            if (!_inited || bytes == 0) return IntPtr.Zero;

            var hp = new HeapProperties { Type = D3D12_HEAP_TYPE_UPLOAD };
            var bd = ResourceDesc.Buffer(bytes);
            // UPLOAD 堆资源的初始状态必须是 GENERIC_READ。
            int hr = Device_CreateCommittedResource(_device, &hp, D3D12_HEAP_FLAG_NONE, &bd,
                D3D12_RESOURCE_STATE_GENERIC_READ, null, IID_ID3D12Resource, out IntPtr res);
            if (hr < 0 || res == IntPtr.Zero)
            {
                if (IsDeviceRemovedHr(hr)) HandleDeviceRemoved("CreateUploadBuffer", hr);
                else DebugState = $"D3D12: CreateUploadBuffer {bytes}B hr=0x{hr:X8}";
                return IntPtr.Zero;
            }

            if (mapped != null)
            {
                var range = new Range { Begin = UIntPtr.Zero, End = UIntPtr.Zero };
                void* p = null;
                if (Resource_Map(res, 0, &range, &p) < 0 || p == null)
                {
                    DebugState = "D3D12: UploadBuffer Map 失败";
                    Marshal.Release(res);
                    return IntPtr.Zero;
                }
                *mapped = p;
            }
            return res;
        }

        /// <summary>
        /// 把 CPU 像素上传成 DEFAULT 堆纹理并置于着色器可读状态，返回纹理指针。
        /// UPLOAD 堆只接受 buffer，所以必须走 buffer → CopyTextureRegion → 纹理。
        /// 行距按 256 对齐，srcPitch 可以小于对齐后的行距。
        /// </summary>
        public static bool UploadTexture2D(int w, int h, int format, byte* src, int srcPitch, out IntPtr texture)
        {
            texture = IntPtr.Zero;
            if (!EnsureInit() || w <= 0 || h <= 0 || src == null || srcPitch <= 0) return false;

            IntPtr upload = IntPtr.Zero, tex = IntPtr.Zero;
            try
            {
                uint rowPitch = (uint)((srcPitch + 255) & ~255);
                ulong total = (ulong)rowPitch * (ulong)h;

                var hpu = new HeapProperties { Type = D3D12_HEAP_TYPE_UPLOAD };
                var bd = ResourceDesc.Buffer(total);
                int hr = Device_CreateCommittedResource(_device, &hpu, D3D12_HEAP_FLAG_NONE, &bd,
                    D3D12_RESOURCE_STATE_GENERIC_READ, null, IID_ID3D12Resource, out upload);
                if (hr < 0 || upload == IntPtr.Zero) { DebugState = $"D3D12: 上传缓冲创建失败 hr=0x{hr:X8}"; return false; }

                var range = new Range { Begin = UIntPtr.Zero, End = UIntPtr.Zero };
                void* mapped = null;
                if (Resource_Map(upload, 0, &range, &mapped) < 0 || mapped == null)
                {
                    DebugState = "D3D12: 上传缓冲 Map 失败";
                    return false;
                }
                byte* dst = (byte*)mapped;
                int copyW = srcPitch;
                for (int y = 0; y < h; y++)
                {
                    Buffer.MemoryCopy(src + (long)y * srcPitch, dst + (long)y * rowPitch, copyW, copyW);
                }
                Resource_Unmap(upload, 0, null);

                tex = CreateTexture2D(w, h, format, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST);
                if (tex == IntPtr.Zero) { DebugState = "D3D12: 上传纹理创建失败 / " + DebugState; return false; }

                if (!BeginRecording()) return false;

                var dstLoc = new TextureCopyLocation
                {
                    Resource = tex,
                    Type = 0,                                    // SUBRESOURCE_INDEX
                    Footprint = new PlacedSubresourceFootprint { Offset = 0 },
                };
                var srcLoc = new TextureCopyLocation
                {
                    Resource = upload,
                    Type = 1,                                    // PLACED_FOOTPRINT
                    Footprint = new PlacedSubresourceFootprint
                    {
                        Offset = 0,
                        Footprint = new SubresourceFootprint
                        {
                            Format = format,
                            Width = (uint)w,
                            Height = (uint)h,
                            Depth = 1,
                            RowPitch = rowPitch,
                        },
                    },
                };
                List_CopyTextureRegion(_list, &dstLoc, 0, 0, 0, &srcLoc, null);

                Transition(tex, D3D12_RESOURCE_STATE_COPY_DEST,
                    D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
                if (!EndRecordingAndWait()) return false;

                texture = tex;
                return true;
            }
            catch (Exception ex)
            {
                DebugState = "D3D12: 上传纹理异常 " + ex.Message;
                return false;
            }
            finally
            {
                if (upload != IntPtr.Zero) Marshal.Release(upload);
                if (texture == IntPtr.Zero && tex != IntPtr.Zero) Marshal.Release(tex);
            }
        }

        // ================= 绘制 =================

        /// <summary>
        /// 与原版 Offscreen::draw 对齐：先把 content blit 到目标，再画玻璃。
        /// 玻璃是 premultiplied alpha 混合，底色必须是 content，不能是透明清屏色。
        /// blitTable 指向 content 的 SRV（pyramid root signature 的 t0），srvTable 指向玻璃的 t0..t4。
        /// </summary>
        public static bool DrawContentThenGlass(int w, int h, IntPtr rootSig, IntPtr pso,
            IntPtr blitRoot, IntPtr blitPso, IntPtr srvHeap, GpuDescriptorHandle srvTable,
            GpuDescriptorHandle blitTable, float* globals16, uint instanceCount, int rtvFormat, byte* dst, int dstPitch)
        {
            if (!EnsureInit()) return false;
            if (rootSig == IntPtr.Zero || pso == IntPtr.Zero || blitRoot == IntPtr.Zero || blitPso == IntPtr.Zero
                || srvHeap == IntPtr.Zero || w <= 0 || h <= 0 || instanceCount == 0) return false;

            IntPtr rt = IntPtr.Zero, rtHeap = IntPtr.Zero, readback = IntPtr.Zero;
            try
            {
                rt = CreateTexture2D(w, h, rtvFormat, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET,
                    D3D12_RESOURCE_STATE_RENDER_TARGET);
                if (rt == IntPtr.Zero) { DebugState = "D3D12: 玻璃 RT 创建失败 / " + DebugState; return false; }
                readback = CreateReadbackBuffer(w, h, rtvFormat, out uint rowPitch, out uint numRows);
                if (readback == IntPtr.Zero) { DebugState = "D3D12: 回读缓冲失败 / " + DebugState; return false; }
                rtHeap = CreateRtvHeap(1, out CpuDescriptorHandle rtv);
                if (rtHeap == IntPtr.Zero) { DebugState = "D3D12: RTV 堆失败"; return false; }
                CreateRtv(rt, rtv);

                if (!BeginRecording()) return false;
                List_OMSetRenderTargets(_list, 1, &rtv, 0, null);

                var vp = new Viewport { TopLeftX = 0, TopLeftY = 0, Width = w, Height = h, MinDepth = 0f, MaxDepth = 1f };
                List_RSSetViewports(_list, 1, &vp);
                var sc = new Rect { Left = 0, Top = 0, Right = w, Bottom = h };
                List_RSSetScissorRects(_list, 1, &sc);

                IntPtr heap = srvHeap;
                List_SetDescriptorHeaps(_list, 1, &heap);

                // 全屏 blit：content → target（这是原版 draw 的第一步）
                List_SetGraphicsRootSignature(_list, blitRoot);
                List_SetPipelineState(_list, blitPso);
                List_IASetPrimitiveTopology(_list, D3D12_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                List_SetGraphicsRootDescriptorTable(_list, 0, blitTable);
                List_DrawInstanced(_list, 3, 1, 0, 0);

                // 玻璃：叠在 content 上
                List_SetGraphicsRootSignature(_list, rootSig);
                List_SetPipelineState(_list, pso);
                List_IASetPrimitiveTopology(_list, D3D12_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
                List_SetGraphicsRoot32BitConstants(_list, 0, 16, globals16, 0);
                List_SetGraphicsRootDescriptorTable(_list, 1, srvTable);
                List_DrawInstanced(_list, 4, instanceCount, 0, 0);

                Transition(rt, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE);
                CopyTextureToBuffer(readback, rt, w, h, rtvFormat, rowPitch);
                if (!EndRecordingAndWait()) return false;

                return ReadbackBuffer(readback, w, h, rowPitch, numRows, dst, dstPitch);
            }
            catch (Exception ex)
            {
                DebugState = "D3D12: content+glass 绘制异常 " + ex.Message;
                return false;
            }
            finally
            {
                if (rtHeap != IntPtr.Zero) Marshal.Release(rtHeap);
                if (readback != IntPtr.Zero) Marshal.Release(readback);
                if (rt != IntPtr.Zero) Marshal.Release(rt);
            }
        }

        /// <summary>
        /// 跑一遍玻璃 pass 并把结果回读到 dst（BGRA8888）。
        /// globals16 是 16 个 float：viewport(x,y,1/w,1/h) / misc(scale,levels,dark,touch) / light / touch。
        /// srvTable 必须指向按 t0..t4 顺序排好的 5 个 SRV。
        /// </summary>
        public static bool DrawGlass(int w, int h, IntPtr rootSig, IntPtr pso,
            IntPtr srvHeap, GpuDescriptorHandle srvTable, float* globals16,
            uint instanceCount, int rtvFormat, byte* dst, int dstPitch)
        {
            if (!EnsureInit()) return false;
            if (rootSig == IntPtr.Zero || pso == IntPtr.Zero || srvHeap == IntPtr.Zero) return false;
            if (w <= 0 || h <= 0 || instanceCount == 0) return false;

            IntPtr rt = IntPtr.Zero, rtHeap = IntPtr.Zero, readback = IntPtr.Zero;
            try
            {
                rt = CreateTexture2D(w, h, rtvFormat, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET,
                    D3D12_RESOURCE_STATE_RENDER_TARGET);
                if (rt == IntPtr.Zero) { DebugState = "D3D12: 玻璃 RT 创建失败 / " + DebugState; return false; }

                readback = CreateReadbackBuffer(w, h, rtvFormat, out uint rowPitch, out uint numRows);
                if (readback == IntPtr.Zero) { DebugState = "D3D12: 玻璃回读缓冲创建失败 / " + DebugState; return false; }

                rtHeap = CreateRtvHeap(1, out CpuDescriptorHandle rtv);
                if (rtHeap == IntPtr.Zero) { DebugState = "D3D12: 玻璃 RTV 堆创建失败"; return false; }
                CreateRtv(rt, rtv);

                if (!BeginRecording()) return false;

                List_OMSetRenderTargets(_list, 1, &rtv, 0, null);

                var vp = new Viewport { TopLeftX = 0, TopLeftY = 0, Width = w, Height = h, MinDepth = 0f, MaxDepth = 1f };
                List_RSSetViewports(_list, 1, &vp);
                var sc = new Rect { Left = 0, Top = 0, Right = w, Bottom = h };
                List_RSSetScissorRects(_list, 1, &sc);

                IntPtr heap = srvHeap;
                List_SetDescriptorHeaps(_list, 1, &heap);
                List_SetGraphicsRootSignature(_list, rootSig);
                List_SetPipelineState(_list, pso);
                List_IASetPrimitiveTopology(_list, D3D12_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);

                List_SetGraphicsRoot32BitConstants(_list, 0, 16, globals16, 0);
                List_SetGraphicsRootDescriptorTable(_list, 1, srvTable);

                List_DrawInstanced(_list, 4, instanceCount, 0, 0);

                Transition(rt, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE);
                CopyTextureToBuffer(readback, rt, w, h, rtvFormat, rowPitch);
                if (!EndRecordingAndWait()) return false;

                if (!ReadbackBuffer(readback, w, h, rowPitch, numRows, dst, dstPitch))
                {
                    DebugState = "D3D12: 玻璃回读失败";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                DebugState = "D3D12: 玻璃绘制异常 " + ex.Message;
                return false;
            }
            finally
            {
                if (rtHeap != IntPtr.Zero) Marshal.Release(rtHeap);
                if (readback != IntPtr.Zero) Marshal.Release(readback);
                if (rt != IntPtr.Zero) Marshal.Release(rt);
            }
        }
    }
}
