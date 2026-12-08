using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NotchPeninsula
{
    // D3D12 离屏渲染上下文 —— 液态玻璃 Rust 版材质的 GPU 后端。
    //
    // 为什么是 D3D12 而不是已有的 D3D11（DxgiBackdrop 用的那套）：
    //   原版 liquid-rust 在 Windows 上由 wgpu 走 DX12 后端，着色器经 naga 生成 HLSL 后交给 dxc。
    //   要用同一份 WGSL 编译出同源指令，必须同 API + 同编译器（dxc / SM 6.x）。
    //   D3D11 只支持 fxc / SM 5.0，指令选择不同，逐像素一致不可达。
    //
    // 实现约定（别踩这些坑）：
    //   · 全部走 vtable 直调，不声明完整 COM 接口。D3D12 接口动辄五六十个方法，
    //     整串声明既冗长又极易错位；这里只按下标调真正用到的那些。
    //     下标来源：Windows SDK 10.0.26100.0 um/d3d12.h 的 C++ 分支虚方法顺序。
    //     ⚠️ GetResourceAllocationInfo / GetCustomHeapProperties 的值返回重载在本版 SDK 里
    //        是 inline wrapper，**不占 vtable 槽**；按 C++ 重载数硬数会多出 2 槽，
    //        直接后果是 CreateCommittedResource / CreateFence 全部后移 2 位（调用即访问违例）。
    //        当前表已用运行时实测校准：CreateFence=36（返回 S_OK 且句柄有效）、
    //        GetNodeCount=7（返回 1）、GetDescriptorHandleIncrementSize(RTV)=15（返回 32）。
    //   · 只在渲染线程调用，单线程录制命令列表，不加锁。
    //   · 任何一步失败都置 _failed 并永久回退 CPU 材质（用户不该因为 GPU 路径挂掉而失去玻璃）。
    //   · 不做 swapchain：材质输出是离屏位图，结果 readback 回 CPU 交给 Skia 合成。
    internal static unsafe partial class D3D12Context
    {
        // ---- 常量 ----
        private const int D3D_FEATURE_LEVEL_11_0 = 0xb000;

        private const int D3D12_COMMAND_LIST_TYPE_DIRECT = 0;
        private const int D3D12_COMMAND_QUEUE_FLAG_NONE = 0;

        private const int D3D12_HEAP_TYPE_DEFAULT = 1;
        private const int D3D12_HEAP_TYPE_READBACK = 3;
        private const int D3D12_HEAP_FLAG_NONE = 0;

        private const int D3D12_RESOURCE_DIMENSION_TEXTURE2D = 3;
        private const int D3D12_RESOURCE_DIMENSION_BUFFER = 1;
        private const int D3D12_TEXTURE_LAYOUT_UNKNOWN = 0;
        private const int D3D12_TEXTURE_LAYOUT_ROW_MAJOR = 1;
        private const int D3D12_RESOURCE_FLAG_NONE = 0;
        /// <summary>0x1 —— 注意不是 0x2，0x2 是 ALLOW_DEPTH_STENCIL，配 BGRA8 会被拒为 E_INVALIDARG。</summary>
        private const int D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET = 0x1;

        private const int D3D12_RESOURCE_STATE_RENDER_TARGET = 4;
        private const int D3D12_RESOURCE_STATE_COPY_DEST = 0x400;
        private const int D3D12_RESOURCE_STATE_COPY_SOURCE = 0x800;

        private const int D3D12_DESCRIPTOR_HEAP_TYPE_RTV = 2;
        private const int D3D12_DESCRIPTOR_HEAP_FLAG_NONE = 0;

        private const int D3D12_RESOURCE_BARRIER_TYPE_TRANSITION = 0;
        private const int D3D12_RESOURCE_BARRIER_FLAG_NONE = 0;

        private const int D3D12_FENCE_FLAG_NONE = 0;

        /// <summary>DXGI_FORMAT_B8G8R8A8_UNORM —— 与 NPS 全链路的 Bgra8888 一致。</summary>
        public const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;

        /// <summary>
        /// DXGI_FORMAT_B8G8R8A8_UNORM_SRGB —— liquid-rust 的目标格式。
        /// 原版 renderer 用的 Rgba8UnormSrgb，玻璃着色器全程在 pow(1/2.2) 空间运算，
        /// 末尾 decode() 回线性再输出，靠硬件的 sRGB 编码写进目标。
        /// 换成 _UNORM（线性）会整体压暗，不是可选项。
        /// </summary>
        public const int DXGI_FORMAT_B8G8R8A8_UNORM_SRGB = 91;

        /// <summary>DXGI_FORMAT_R8G8B8A8_UNORM_SRGB = 29 —— liquid-rust 原版 Rgba8UnormSrgb 的真实映射。</summary>
        public const int DXGI_FORMAT_R8G8B8A8_UNORM_SRGB = 29;

        /// <summary>DXGI_FORMAT_R16G16B16A16_FLOAT —— liquid-rust 金字塔纹理的格式。</summary>
        public const int DXGI_FORMAT_R16G16B16A16_FLOAT = 10;

        /// <summary>DXGI_FORMAT_R32G32B32A32_FLOAT。</summary>
        public const int DXGI_FORMAT_R32G32B32A32_FLOAT = 2;

        /// <summary>D3D12_RTV_DIMENSION_TEXTURE2D（UNKNOWN=0, BUFFER=1, TEXTURE1D=2, TEXTURE1D_ARRAY=3, TEXTURE2D=4）。</summary>
        public const int D3D12_RTV_DIMENSION_TEXTURE2D = 4;

        /// <summary>D3D12 纹理行距对齐要求：COPY 目标/源的行距必须是 256 的倍数。</summary>
        private const int TEXTURE_DATA_PITCH_ALIGNMENT = 256;

        private static readonly Guid IID_ID3D12Device = new("189819f1-1db6-4b57-be54-1821339b85f7");
        private static readonly Guid IID_ID3D12CommandQueue = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        private static readonly Guid IID_ID3D12CommandAllocator = new("6102dee4-af59-4b09-b999-b44d73f09b24");
        private static readonly Guid IID_ID3D12GraphicsCommandList = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
        private static readonly Guid IID_ID3D12Fence = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        private static readonly Guid IID_ID3D12Resource = new("696442be-a72e-4059-bc79-5b5c98040fad");
        private static readonly Guid IID_ID3D12DescriptorHeap = new("8efb471d-616c-4f49-90f7-127bb763fa51");
        private static readonly Guid IID_ID3D12RootSignature = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
        private static readonly Guid IID_ID3D12PipelineState = new("765a30f3-f624-4c6f-a828-ace948622445");

        // ---- 会话状态 ----
        private static IntPtr _device;
        private static IntPtr _queue;
        private static IntPtr _allocator;
        private static IntPtr _list;
        private static IntPtr _fence;
        private static IntPtr _fenceEvent;
        private static ulong _fenceValue;

        private static bool _inited;
        private static bool _failed;

        /// <summary>诊断行：最近一次初始化/提交的结果，供设置页与日志读取。</summary>
        public static string DebugState { get; private set; } = "D3D12: 未初始化";

        /// <summary>后端是否可用（初始化成功且没有永久失败）。</summary>
        public static bool Available => _inited && !_failed;

        // ================= 结构体 =================
        // 布局与 d3d12.h 一一对应；尺寸由 Marshal.SizeOf 自检（见 SelfTest）。

        [StructLayout(LayoutKind.Sequential)]
        public struct CommandQueueDesc
        {
            public int Type;
            public int Priority;
            public int Flags;
            public uint NodeMask;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HeapProperties
        {
            public int Type;
            public int CPUPageProperty;
            public int MemoryPoolPreference;
            public uint CreationNodeMask;
            public uint VisibleNodeMask;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SampleDesc
        {
            public uint Count;
            public uint Quality;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResourceDesc
        {
            public int Dimension;
            public ulong Alignment;
            public ulong Width;
            public uint Height;
            public ushort DepthOrArraySize;
            public ushort MipLevels;
            public int Format;
            public SampleDesc SampleDesc;
            public int Layout;
            public int Flags;

            public static ResourceDesc Texture2D(int w, int h, int format, int flags) => new()
            {
                Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D,
                Alignment = 0,
                Width = (ulong)w,
                Height = (uint)h,
                DepthOrArraySize = 1,
                MipLevels = 1,
                Format = format,
                SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
                Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
                Flags = flags,
            };

            /// <summary>带 mip 链的 2D 纹理（liquid-rust 金字塔）。</summary>
            public static ResourceDesc Texture2D(int w, int h, int format, int flags, uint mipLevels) => new()
            {
                Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D,
                Alignment = 0,
                Width = (ulong)w,
                Height = (uint)h,
                DepthOrArraySize = 1,
                MipLevels = (ushort)mipLevels,
                Format = format,
                SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
                Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN,
                Flags = flags,
            };

            /// <summary>BUFFER 资源（回读中转）。Format 必须 UNKNOWN，Layout 必须 ROW_MAJOR。</summary>
            public static ResourceDesc Buffer(ulong bytes) => new()
            {
                Dimension = D3D12_RESOURCE_DIMENSION_BUFFER,
                Alignment = 0,
                Width = bytes,
                Height = 1,
                DepthOrArraySize = 1,
                MipLevels = 1,
                Format = 0,                      // DXGI_FORMAT_UNKNOWN
                SampleDesc = new SampleDesc { Count = 1, Quality = 0 },
                Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
                Flags = D3D12_RESOURCE_FLAG_NONE,
            };
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SubresourceFootprint
        {
            public int Format;
            public uint Width;
            public uint Height;
            public uint Depth;
            public uint RowPitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PlacedSubresourceFootprint
        {
            public ulong Offset;
            public SubresourceFootprint Footprint;
        }

        /// <summary>
        /// D3D12_TEXTURE_COPY_LOCATION。Type 决定末位 union 的解释：
        /// 0 = SUBRESOURCE_INDEX（union 处是 UINT 子资源号），1 = PLACED_FOOTPRINT。
        /// 两者共用一个 8 字节起点，用 Footprint.Offset 承载子资源号即可（0 时同义）。
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct TextureCopyLocation
        {
            public IntPtr Resource;
            public int Type;
            public PlacedSubresourceFootprint Footprint;   // 32B，Sequential 自动补 4B 对齐填充
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DescriptorHeapDesc
        {
            public int Type;
            public uint NumDescriptors;
            public int Flags;
            public uint NodeMask;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct CpuDescriptorHandle
        {
            public UIntPtr Ptr;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct GpuDescriptorHandle
        {
            public ulong Ptr;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResourceTransitionBarrier
        {
            public IntPtr Resource;
            public uint Subresource;
            public int StateBefore;
            public int StateAfter;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ResourceBarrier
        {
            public int Type;
            public int Flags;
            public ResourceTransitionBarrier Transition;

            public static ResourceBarrier TransitionTo(IntPtr resource, int before, int after) => new()
            {
                Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
                Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE,
                Transition = new ResourceTransitionBarrier
                {
                    Resource = resource,
                    Subresource = 0,          // 单子资源纹理：0 即「全部」（多 mip 纹理请用带 subresource 的重载）
                    StateBefore = before,
                    StateAfter = after,
                },
            };

            /// <summary>只转换指定子资源。多 mip 纹理逐层写入时必须这样，否则把还在被采样的层一起转走。</summary>
            public static ResourceBarrier TransitionTo(IntPtr resource, int before, int after, uint subresource) => new()
            {
                Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
                Flags = D3D12_RESOURCE_BARRIER_FLAG_NONE,
                Transition = new ResourceTransitionBarrier
                {
                    Resource = resource,
                    Subresource = subresource,
                    StateBefore = before,
                    StateAfter = after,
                },
            };
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Range
        {
            public UIntPtr Begin;
            public UIntPtr End;
        }

        // ================= vtable 直调 =================

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static IntPtr Slot(IntPtr p, int i) => ((IntPtr*)(*(IntPtr*)p))[i];

        // ---- ID3D12Device ----
        private static int Device_CreateCommandQueue(IntPtr dev, CommandQueueDesc* desc, in Guid iid, out IntPtr queue)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* pq = &queue)
                return ((delegate* unmanaged<IntPtr, CommandQueueDesc*, Guid*, IntPtr*, int>)Slot(dev, 8))(dev, desc, pi, pq);
        }

        private static int Device_CreateCommandAllocator(IntPtr dev, int type, in Guid iid, out IntPtr alloc)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* pa = &alloc)
                return ((delegate* unmanaged<IntPtr, int, Guid*, IntPtr*, int>)Slot(dev, 9))(dev, type, pi, pa);
        }

        private static int Device_CreateCommandList(IntPtr dev, uint nodeMask, int type,
            IntPtr allocator, IntPtr initialPso, in Guid iid, out IntPtr list)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* pl = &list)
                return ((delegate* unmanaged<IntPtr, uint, int, IntPtr, IntPtr, Guid*, IntPtr*, int>)Slot(dev, 12))(
                    dev, nodeMask, type, allocator, initialPso, pi, pl);
        }

        private static int Device_CreateDescriptorHeap(IntPtr dev, DescriptorHeapDesc* desc, in Guid iid, out IntPtr heap)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* ph = &heap)
                return ((delegate* unmanaged<IntPtr, DescriptorHeapDesc*, Guid*, IntPtr*, int>)Slot(dev, 14))(dev, desc, pi, ph);
        }

        private static uint Device_GetDescriptorHandleIncrementSize(IntPtr dev, int heapType)
            => ((delegate* unmanaged<IntPtr, int, uint>)Slot(dev, 15))(dev, heapType);

        private static int Device_CreateRootSignature(IntPtr dev, uint nodeMask, byte* blob, UIntPtr blobLen,
            in Guid iid, out IntPtr rootSig)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* pr = &rootSig)
                return ((delegate* unmanaged<IntPtr, uint, byte*, UIntPtr, Guid*, IntPtr*, int>)Slot(dev, 16))(
                    dev, nodeMask, blob, blobLen, pi, pr);
        }

        private static void Device_CreateRenderTargetView(IntPtr dev, IntPtr resource, RenderTargetViewDesc* desc, CpuDescriptorHandle handle)
            => ((delegate* unmanaged<IntPtr, IntPtr, RenderTargetViewDesc*, CpuDescriptorHandle, void>)Slot(dev, 20))(dev, resource, desc, handle);

        private static int Device_CreateCommittedResource(IntPtr dev, HeapProperties* heapProps, uint heapFlags,
            ResourceDesc* desc, int initialState, void* optimizedClearValue, in Guid iid, out IntPtr resource)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* pr = &resource)
                return ((delegate* unmanaged<IntPtr, HeapProperties*, uint, ResourceDesc*, int, void*, Guid*, IntPtr*, int>)Slot(dev, 27))(
                    dev, heapProps, heapFlags, desc, initialState, optimizedClearValue, pi, pr);
        }

        private static int Device_CreateFence(IntPtr dev, ulong initialValue, int flags, in Guid iid, out IntPtr fence)
        {
            fixed (Guid* pi = &iid) fixed (IntPtr* pf = &fence)
                return ((delegate* unmanaged<IntPtr, ulong, int, Guid*, IntPtr*, int>)Slot(dev, 36))(dev, initialValue, flags, pi, pf);
        }

        private static void Device_GetCopyableFootprints(IntPtr dev, ResourceDesc* desc, uint firstSub, uint numSubs,
            ulong baseOffset, void* layouts, void* numRows, void* rowSizeInBytes, ulong* totalBytes)
            => ((delegate* unmanaged<IntPtr, ResourceDesc*, uint, uint, ulong, void*, void*, void*, ulong*, void>)Slot(dev, 38))(
                dev, desc, firstSub, numSubs, baseOffset, layouts, numRows, rowSizeInBytes, totalBytes);

        /// <summary>设备移除的具体原因（DXGI_ERROR_*）。设备移除后调用才有效。</summary>
        private static int Device_GetDeviceRemovedReason(IntPtr dev)
            => ((delegate* unmanaged<IntPtr, int>)Slot(dev, 37))(dev);

        // ---- ID3D12CommandQueue ----
        private static void Queue_ExecuteCommandLists(IntPtr queue, uint count, IntPtr* lists)
            => ((delegate* unmanaged<IntPtr, uint, IntPtr*, void>)Slot(queue, 10))(queue, count, lists);

        private static int Queue_Signal(IntPtr queue, IntPtr fence, ulong value)
            => ((delegate* unmanaged<IntPtr, IntPtr, ulong, int>)Slot(queue, 14))(queue, fence, value);

        // ---- ID3D12CommandAllocator ----
        private static int Allocator_Reset(IntPtr alloc)
            => ((delegate* unmanaged<IntPtr, int>)Slot(alloc, 8))(alloc);

        // ---- ID3D12GraphicsCommandList ----
        private static int List_Close(IntPtr list)
            => ((delegate* unmanaged<IntPtr, int>)Slot(list, 9))(list);

        private static int List_Reset(IntPtr list, IntPtr allocator, IntPtr initialPso)
            => ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, int>)Slot(list, 10))(list, allocator, initialPso);

        private static void List_CopyResource(IntPtr list, IntPtr dst, IntPtr src)
            => ((delegate* unmanaged<IntPtr, IntPtr, IntPtr, void>)Slot(list, 17))(list, dst, src);

        private static void List_CopyTextureRegion(IntPtr list, TextureCopyLocation* dst, uint dstX, uint dstY, uint dstZ,
            TextureCopyLocation* src, void* srcBox)
            => ((delegate* unmanaged<IntPtr, TextureCopyLocation*, uint, uint, uint, TextureCopyLocation*, void*, void>)Slot(list, 16))(
                list, dst, dstX, dstY, dstZ, src, srcBox);

        private static void List_ResourceBarrier(IntPtr list, uint count, ResourceBarrier* barriers)
            => ((delegate* unmanaged<IntPtr, uint, ResourceBarrier*, void>)Slot(list, 26))(list, count, barriers);

        private static void List_OMSetRenderTargets(IntPtr list, uint count, CpuDescriptorHandle* rtvs, int singleRange, CpuDescriptorHandle* dsv)
            => ((delegate* unmanaged<IntPtr, uint, CpuDescriptorHandle*, int, CpuDescriptorHandle*, void>)Slot(list, 46))(
                list, count, rtvs, singleRange, dsv);

        private static void List_ClearRenderTargetView(IntPtr list, CpuDescriptorHandle rtv, float* color, uint numRects, void* rects)
            => ((delegate* unmanaged<IntPtr, CpuDescriptorHandle, float*, uint, void*, void>)Slot(list, 48))(
                list, rtv, color, numRects, rects);

        // ---- ID3D12Fence ----
        private static ulong Fence_GetCompletedValue(IntPtr fence)
            => ((delegate* unmanaged<IntPtr, ulong>)Slot(fence, 8))(fence);

        private static int Fence_SetEventOnCompletion(IntPtr fence, ulong value, IntPtr hEvent)
            => ((delegate* unmanaged<IntPtr, ulong, IntPtr, int>)Slot(fence, 9))(fence, value, hEvent);

        // ---- ID3D12Resource ----
        private static int Resource_Map(IntPtr res, uint subresource, Range* readRange, void** data)
            => ((delegate* unmanaged<IntPtr, uint, Range*, void**, int>)Slot(res, 8))(res, subresource, readRange, data);

        private static void Resource_Unmap(IntPtr res, uint subresource, Range* writtenRange)
            => ((delegate* unmanaged<IntPtr, uint, Range*, void>)Slot(res, 9))(res, subresource, writtenRange);

        // ---- ID3D12DescriptorHeap ----
        // 前缀 8（IUnknown 3 + ID3D12Object 4 + ID3D12DeviceChild 1），GetDesc 在 8，
        // 所以取句柄是 9 —— 不是 10。静态数头文件时 GetDesc 会被算两次，容易偏 1。
        private static void Heap_GetCpuHandleForHeapStart(IntPtr heap, CpuDescriptorHandle* handle)
            => ((delegate* unmanaged<IntPtr, CpuDescriptorHandle*, void>)Slot(heap, 9))(heap, handle);

        // ================= 原生入口 =================

        [DllImport("d3d12.dll", ExactSpelling = true)]
        private static extern int D3D12CreateDevice(IntPtr adapter, int minimumFeatureLevel, in Guid riid, out IntPtr device);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateEventW(IntPtr attributes, int manualReset, int initialState, IntPtr name);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int CloseHandle(IntPtr handle);

        private const uint INFINITE = 0xFFFFFFFF;

        // ================= 初始化 =================

        /// <summary>
        /// 建立设备 / 队列 / 分配器 / 命令列表 / 围栏。失败置永久回退标记。
        /// 首次调用有几十毫秒的驱动初始化开销，应在渲染线程预热，不要放在展开动画的关键帧里。
        /// </summary>
        public static bool EnsureInit()
        {
            if (_inited) return true;
            if (_failed) return false;

            try
            {
                int hr = D3D12CreateDevice(IntPtr.Zero, D3D_FEATURE_LEVEL_11_0, IID_ID3D12Device, out IntPtr device);
                if (hr < 0 || device == IntPtr.Zero)
                {
                    Fail($"D3D12CreateDevice 失败 hr=0x{hr:X8}");
                    return false;
                }
                _device = device;

                var qd = new CommandQueueDesc
                {
                    Type = D3D12_COMMAND_LIST_TYPE_DIRECT,
                    Priority = 0,                      // D3D12_COMMAND_QUEUE_PRIORITY_NORMAL
                    Flags = D3D12_COMMAND_QUEUE_FLAG_NONE,
                    NodeMask = 0,
                };
                hr = Device_CreateCommandQueue(_device, &qd, IID_ID3D12CommandQueue, out _queue);
                if (hr < 0 || _queue == IntPtr.Zero) { Fail($"CreateCommandQueue hr=0x{hr:X8}"); return false; }

                hr = Device_CreateCommandAllocator(_device, D3D12_COMMAND_LIST_TYPE_DIRECT, IID_ID3D12CommandAllocator, out _allocator);
                if (hr < 0 || _allocator == IntPtr.Zero) { Fail($"CreateCommandAllocator hr=0x{hr:X8}"); return false; }

                // 初始 PSO 传空：阶段 2 只做清屏，PSO 由管线层按需绑定。
                hr = Device_CreateCommandList(_device, 0, D3D12_COMMAND_LIST_TYPE_DIRECT, _allocator, IntPtr.Zero,
                    IID_ID3D12GraphicsCommandList, out _list);
                if (hr < 0 || _list == IntPtr.Zero) { Fail($"CreateCommandList hr=0x{hr:X8}"); return false; }

                // 命令列表创建后处于打开状态，提交前必须先 Close 一次，否则首次 Reset 会失败。
                List_Close(_list);

                hr = Device_CreateFence(_device, 0, D3D12_FENCE_FLAG_NONE, IID_ID3D12Fence, out _fence);
                if (hr < 0 || _fence == IntPtr.Zero) { Fail($"CreateFence hr=0x{hr:X8}"); return false; }

                _fenceEvent = CreateEventW(IntPtr.Zero, 0, 0, IntPtr.Zero);
                if (_fenceEvent == IntPtr.Zero) { Fail("CreateEvent 失败"); return false; }

                _fenceValue = 0;
                _inited = true;
                _generation++;
                DebugState = "D3D12: 设备就绪";
                return true;
            }
            catch (Exception ex)
            {
                Fail("初始化异常：" + ex.Message);
                return false;
            }
        }

        private static void Fail(string why)
        {
            _failed = true;
            DebugState = "D3D12: " + why;
            Release();
        }

        private const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
        private const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);
        private const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);

        private static bool IsDeviceRemovedHr(int hr)
            => hr is DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_HUNG or DXGI_ERROR_DEVICE_RESET;

        /// <summary>
        /// 设备被移除/挂起（TDR 等）时释放整套对象并清掉永久失败标记：
        /// 与 Fail() 的区别是允许下一帧 EnsureInit 重建设备，玻璃短暂回退而非永久消失。
        /// Release() 会递增 Generation，缓存了 D3D12 指针的调用方据此失效。
        /// </summary>
        private static long _removedLogMs;

        private static void HandleDeviceRemoved(string where, int hr)
        {
            DebugState = $"D3D12: {where} 设备移除 hr=0x{hr:X8} —— 已释放，下帧自动重建";
            if (Environment.TickCount64 - _removedLogMs >= 5000)
            {
                _removedLogMs = Environment.TickCount64;
                Logger.Warn("[液态玻璃重制版] " + DebugState);
            }
            Release();
            _failed = false;
        }

        /// <summary>释放全部 D3D12 对象。材质切回 CPU 路径 / 进程退出时调用。</summary>
        public static void Release()
        {
            if (_list != IntPtr.Zero) { Marshal.Release(_list); _list = IntPtr.Zero; }
            if (_allocator != IntPtr.Zero) { Marshal.Release(_allocator); _allocator = IntPtr.Zero; }
            if (_fence != IntPtr.Zero) { Marshal.Release(_fence); _fence = IntPtr.Zero; }
            if (_queue != IntPtr.Zero) { Marshal.Release(_queue); _queue = IntPtr.Zero; }
            if (_device != IntPtr.Zero) { Marshal.Release(_device); _device = IntPtr.Zero; }
            if (_fenceEvent != IntPtr.Zero) { CloseHandle(_fenceEvent); _fenceEvent = IntPtr.Zero; }
            _fenceValue = 0;
            _inited = false;
            _generation++;
        }

        /// <summary>设备生命周期代数：每次建好/释放整套对象时递增。缓存了 D3D12 资源的调用方用它失效缓存。</summary>
        internal static int Generation => _generation;
        private static int _generation;

        // ---- 映射内存有效性校验：把「写已释放/去提交的内存」这类硬崩溃降级为优雅回退 ----

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_BASIC_INFORMATION
        {
            public void* BaseAddress;
            public void* AllocationBase;
            public uint AllocationProtect;
            public UIntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern UIntPtr VirtualQuery(void* lpAddress, MEMORY_BASIC_INFORMATION* lpBuffer, UIntPtr dwLength);

        private const uint MEM_COMMIT = 0x1000;
        private const uint PAGE_READWRITE = 0x04;
        private const uint PAGE_WRITECOPY = 0x08;
        private const uint PAGE_EXECUTE_READWRITE = 0x40;
        private const uint PAGE_EXECUTE_WRITECOPY = 0x80;

        /// <summary>确认 [p, p+bytes) 整段都是已提交且可写的内存；失败则调用方必须放弃本次写入。</summary>
        public static bool ValidateMapped(void* p, long bytes)
        {
            if (p == null || bytes <= 0) return false;
            var mbi = new MEMORY_BASIC_INFORMATION();
            byte* end = (byte*)p + bytes - 1;
            return ValidRange(p, &mbi) && ValidRange(end, &mbi);
        }

        private static bool ValidRange(void* p, MEMORY_BASIC_INFORMATION* mbi)
        {
            if (VirtualQuery(p, mbi, (UIntPtr)sizeof(MEMORY_BASIC_INFORMATION)) == UIntPtr.Zero) return false;
            if (mbi->State != MEM_COMMIT) return false;
            uint pr = mbi->Protect & 0xFF;
            return pr is PAGE_READWRITE or PAGE_WRITECOPY or PAGE_EXECUTE_READWRITE or PAGE_EXECUTE_WRITECOPY;
        }

        /// <summary>清掉「永久失败」标记并重建，用于设置页手动重试。</summary>
        public static void Reinitialize()
        {
            Release();
            _failed = false;
            DebugState = "D3D12: 未初始化";
        }

        // ================= 提交 =================

        /// <summary>
        /// 开始录制：Reset 分配器与命令列表。返回 false 表示后端不可用。
        /// </summary>
        public static bool BeginRecording()
        {
            if (!EnsureInit()) return false;
            int allocHr = Allocator_Reset(_allocator);
            if (allocHr < 0)
            {
                if (IsDeviceRemovedHr(allocHr)) { HandleDeviceRemoved("CommandAllocator.Reset", allocHr); return false; }
                Fail($"CommandAllocator.Reset 失败 hr=0x{allocHr:X8}"); return false;
            }
            int listHr = List_Reset(_list, _allocator, IntPtr.Zero);
            if (listHr < 0)
            {
                if (IsDeviceRemovedHr(listHr)) { HandleDeviceRemoved("CommandList.Reset", listHr); return false; }
                Fail($"CommandList.Reset 失败 hr=0x{listHr:X8}"); return false;
            }
            return true;
        }

        /// <summary>结束录制、提交并等待 GPU 执行完毕（同步屏障）。</summary>
        public static bool EndRecordingAndWait()
        {
            if (!_inited) return false;

            int closeHr = List_Close(_list);
            if (closeHr < 0) { Fail($"CommandList.Close hr=0x{closeHr:X8}"); return false; }

            IntPtr list = _list;
            Queue_ExecuteCommandLists(_queue, 1, &list);

            ulong target = ++_fenceValue;
            if (Queue_Signal(_queue, _fence, target) < 0) { Fail("Queue.Signal 失败"); return false; }

            // 围栏完成值回 UINT64_MAX 是设备被移除的官方信号 —— 此时等待只会挂死。
            ulong done = Fence_GetCompletedValue(_fence);
            if (done == ulong.MaxValue)
            {
                HandleDeviceRemoved("提交后回读围栏", Device_GetDeviceRemovedReason(_device));
                return false;
            }
            if (done >= target) return true;

            if (Fence_SetEventOnCompletion(_fence, target, _fenceEvent) < 0)
            {
                HandleDeviceRemoved("SetEventOnCompletion", Device_GetDeviceRemovedReason(_device));
                return false;
            }
            // 分段等待并复查围栏值：设备移除恰好落在检查与等待之间时围栏永远到不了目标值，
            // 无限等待会把渲染线程（UI 线程）挂死成 Application Hang。最坏 2 秒后按设备移除恢复。
            for (int i = 0; i < 20; i++)
            {
                int w = WaitForSingleObject(_fenceEvent, 100);
                ulong v = Fence_GetCompletedValue(_fence);
                if (v == ulong.MaxValue)
                {
                    HandleDeviceRemoved("等待围栏期间", Device_GetDeviceRemovedReason(_device));
                    return false;
                }
                if (v >= target) return true;
                if (w != 0 && w != 0x102u /*WAIT_TIMEOUT*/)
                {
                    HandleDeviceRemoved("WaitForSingleObject 失败", Device_GetDeviceRemovedReason(_device));
                    return false;
                }
            }
            HandleDeviceRemoved("等待 GPU 超时（2s）", Device_GetDeviceRemovedReason(_device));
            return false;
        }

        /// <summary>录制期间可用的命令列表指针。</summary>
        public static IntPtr CommandList => _list;

        // ================= 资源 helper =================

        /// <summary>创建默认堆上的纹理（RT / SRV 源）。失败时把 HRESULT 写进 DebugState。</summary>
        public static IntPtr CreateTexture2D(int w, int h, int format, int flags, int initialState)
            => CreateTexture2D(w, h, format, flags, initialState, 1);

        /// <summary>带 mip 链的纹理（金字塔）：width/height 是 mip0 的尺寸。</summary>
        public static IntPtr CreateTexture2D(int w, int h, int format, int flags, int initialState, uint mipLevels)
        {
            if (!_inited) return IntPtr.Zero;
            var hp = new HeapProperties { Type = D3D12_HEAP_TYPE_DEFAULT };
            var rd = ResourceDesc.Texture2D(w, h, format, flags, mipLevels);
            int hr = Device_CreateCommittedResource(_device, &hp, D3D12_HEAP_FLAG_NONE, &rd, initialState, null,
                IID_ID3D12Resource, out IntPtr res);
            if (hr < 0 || res == IntPtr.Zero)
            {
                if (IsDeviceRemovedHr(hr)) HandleDeviceRemoved("CreateTexture2D", hr);
                else DebugState = $"D3D12: CreateTexture2D {w}x{h} mips={mipLevels} fmt={format} flags=0x{flags:X} state={initialState} hr=0x{hr:X8}";
                return IntPtr.Zero;
            }
            return res;
        }

        /// <summary>
        /// 创建 READBACK 堆上的 BUFFER 作为回读中转，并用 GetCopyableFootprints 取出行距与总字节。
        /// 不用 READBACK 纹理：纹理在 READBACK 堆上受布局限制，部分驱动直接拒绝；
        /// BUFFER + CopyTextureRegion 是跨驱动都成立的写法。
        /// 调用方拿到的 rowPitch/numRows 就是 GPU 实际排版，回读时按它逐行搬。
        /// </summary>
        public static IntPtr CreateReadbackBuffer(int w, int h, int format, out uint rowPitch, out uint numRows)
        {
            rowPitch = 0;
            numRows = 0;
            if (!_inited) return IntPtr.Zero;

            var texDesc = ResourceDesc.Texture2D(w, h, format, D3D12_RESOURCE_FLAG_NONE);
            ulong total = 0;
            uint rp = 0, nr = 0;
            Device_GetCopyableFootprints(_device, &texDesc, 0, 1, 0, null, &nr, &rp, &total);
            if (rp == 0 || nr == 0 || total == 0)
            {
                DebugState = $"D3D12: GetCopyableFootprints 返回空（{w}x{h} fmt={format}）";
                return IntPtr.Zero;
            }

            // 行距必须 256 对齐（TEXTURE_DATA_PITCH_ALIGNMENT）。
            // 驱动给的 raw 行距在小尺寸下会小于 256（例如 8×8 BGRA8 给 32），
            // 直接拿去 CopyTextureRegion 会让命令列表在 Close 时返回 E_INVALIDARG —— 错在行距，不在拷贝逻辑。
            uint aligned = (uint)((rp + TEXTURE_DATA_PITCH_ALIGNMENT - 1) & ~(TEXTURE_DATA_PITCH_ALIGNMENT - 1));
            ulong need = (ulong)aligned * nr;
            if (need > total) total = need;

            rowPitch = aligned;
            numRows = nr;

            var hp = new HeapProperties { Type = D3D12_HEAP_TYPE_READBACK };
            var bd = ResourceDesc.Buffer(total);
            int hr = Device_CreateCommittedResource(_device, &hp, D3D12_HEAP_FLAG_NONE, &bd,
                D3D12_RESOURCE_STATE_COPY_DEST, null, IID_ID3D12Resource, out IntPtr res);
            if (hr < 0 || res == IntPtr.Zero)
            {
                DebugState = $"D3D12: CreateReadbackBuffer {w}x{h} total={total} hr=0x{hr:X8}";
                return IntPtr.Zero;
            }
            return res;
        }

        /// <summary>建一个 RTV 描述符堆（count 个槽）并返回堆指针与首个 CPU 句柄。</summary>
        public static IntPtr CreateRtvHeap(uint count, out CpuDescriptorHandle first)
        {
            first = default;
            if (!_inited || count == 0) return IntPtr.Zero;
            var hd = new DescriptorHeapDesc
            {
                Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV,
                NumDescriptors = count,
                Flags = D3D12_DESCRIPTOR_HEAP_FLAG_NONE,
                NodeMask = 0,
            };
            if (Device_CreateDescriptorHeap(_device, &hd, IID_ID3D12DescriptorHeap, out IntPtr heap) < 0 || heap == IntPtr.Zero)
                return IntPtr.Zero;

            CpuDescriptorHandle h;
            Heap_GetCpuHandleForHeapStart(heap, &h);
            first = h;
            return heap;
        }

        /// <summary>为纹理创建 RTV（desc 传空 → 按资源自身的 format / 维度取默认视图）。</summary>
        public static void CreateRtv(IntPtr resource, CpuDescriptorHandle handle)
        {
            if (!_inited || resource == IntPtr.Zero) return;
            Device_CreateRenderTargetView(_device, resource, null, handle);
        }

        /// <summary>为多 mip 纹理的单个 mip 建 RTV。金字塔每层写一次。</summary>
        public static void CreateRtvForMip(IntPtr resource, int format, uint mipSlice, CpuDescriptorHandle handle)
        {
            if (!_inited || resource == IntPtr.Zero) return;
            var desc = new RenderTargetViewDesc
            {
                Format = format,
                ViewDimension = D3D12_RTV_DIMENSION_TEXTURE2D,
                Union = new RtvUnion { MipSlice = mipSlice, FirstArraySlice = 0, ArraySize = 0 },
            };
            Device_CreateRenderTargetView(_device, resource, &desc, handle);
        }

        /// <summary>按 RTV 描述符堆的增量步进 CPU 句柄。</summary>
        public static CpuDescriptorHandle OffsetRtv(CpuDescriptorHandle handle, uint index)
        {
            uint step = Device_GetDescriptorHandleIncrementSize(_device, D3D12_DESCRIPTOR_HEAP_TYPE_RTV);
            return new CpuDescriptorHandle { Ptr = (UIntPtr)(handle.Ptr.ToUInt64() + (ulong)step * index) };
        }

        /// <summary>采集 RGBA 清屏色。</summary>
        public static void ClearRenderTarget(CpuDescriptorHandle rtv, float r, float g, float b, float a)
        {
            if (!_inited) return;
            float* color = stackalloc float[4] { r, g, b, a };
            List_OMSetRenderTargets(_list, 1, &rtv, 0, null);
            List_ClearRenderTargetView(_list, rtv, color, 0, null);
        }

        /// <summary>插入一次资源状态转换。</summary>
        public static void Transition(IntPtr resource, int before, int after)
        {
            if (!_inited || resource == IntPtr.Zero) return;
            var b = ResourceBarrier.TransitionTo(resource, before, after);
            List_ResourceBarrier(_list, 1, &b);
        }

        /// <summary>按子资源（mip 序号）单独转换状态。金字塔逐层写入必须用这个，不能整幅转。</summary>
        public static void Transition(IntPtr resource, int before, int after, uint subresource)
        {
            if (!_inited || resource == IntPtr.Zero) return;
            var b = ResourceBarrier.TransitionTo(resource, before, after, subresource);
            List_ResourceBarrier(_list, 1, &b);
        }

        /// <summary>同尺寸同格式的两份纹理整幅拷贝。</summary>
        public static void CopyResource(IntPtr dst, IntPtr src)
        {
            if (!_inited || dst == IntPtr.Zero || src == IntPtr.Zero) return;
            List_CopyResource(_list, dst, src);
        }

        /// <summary>
        /// 把纹理整幅拷进 READBACK BUFFER（配合 CreateReadbackBuffer 得到的 rowPitch 使用）。
        /// 源纹理必须已处于 COPY_SOURCE 状态。
        /// </summary>
        public static void CopyTextureToBuffer(IntPtr dstBuffer, IntPtr srcTexture, int w, int h, int format, uint rowPitch)
            => CopyTextureToBuffer(dstBuffer, srcTexture, w, h, format, rowPitch, 0);

        /// <summary>同上，但可指定源子资源（金字塔按 mip 回读时用）。</summary>
        public static void CopyTextureToBuffer(IntPtr dstBuffer, IntPtr srcTexture, int w, int h, int format, uint rowPitch, uint subresource)
        {
            if (!_inited || dstBuffer == IntPtr.Zero || srcTexture == IntPtr.Zero) return;

            var dst = new TextureCopyLocation
            {
                Resource = dstBuffer,
                Type = 1,                        // D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT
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
            var src = new TextureCopyLocation
            {
                Resource = srcTexture,
                Type = 0,                        // D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX
                Footprint = new PlacedSubresourceFootprint { Offset = subresource },   // union 首 4 字节即 SubresourceIndex
            };
            List_CopyTextureRegion(_list, &dst, 0, 0, 0, &src, null);
        }

        /// <summary>
        /// 把 READBACK BUFFER 整幅读进 dst（BGRA8888，行距 dstPitch）。
        /// 必须在 GPU 执行完毕之后调用（EndRecordingAndWait 已同步）。
        /// 行距用 CreateReadbackBuffer 返回的 GPU 真实值，不自己推算 ——
        /// 对齐规则随格式与驱动变化，算错的表现是斜切/错行的花屏。
        /// </summary>
        public static bool ReadbackBuffer(IntPtr readback, int w, int h, uint rowPitch, uint numRows, byte* dst, int dstPitch)
            => ReadbackBuffer(readback, w, h, rowPitch, numRows, dst, dstPitch, 4);

        /// <summary>同上，bpp 为每像素字节数（RGBA16F 是 8）。</summary>
        public static bool ReadbackBuffer(IntPtr readback, int w, int h, uint rowPitch, uint numRows, byte* dst, int dstPitch, int bpp)
        {
            if (!_inited || readback == IntPtr.Zero || dst == null) return false;
            if (rowPitch == 0 || numRows == 0 || bpp <= 0) return false;

            var range = new Range { Begin = UIntPtr.Zero, End = UIntPtr.Zero };
            void* data = null;
            if (Resource_Map(readback, 0, &range, &data) < 0 || data == null) return false;
            try
            {
                byte* src = (byte*)data;
                int copyW = w * bpp;
                int rows = Math.Min(h, (int)numRows);
                for (int y = 0; y < rows; y++)
                {
                    Buffer.MemoryCopy(src + (long)y * rowPitch, dst + (long)y * dstPitch, dstPitch, copyW);
                }
            }
            finally
            {
                Resource_Unmap(readback, 0, null);
            }
            return true;
        }

        /// <summary>自检用法：把 256 对齐余量也算出来，便于诊断。</summary>
        public static uint GetRowPitch(int w, int h, int format)
        {
            if (!_inited) return 0;
            var rd = ResourceDesc.Texture2D(w, h, format, D3D12_RESOURCE_FLAG_NONE);
            ulong total = 0;
            uint rowPitch = 0, numRows = 0;
            Device_GetCopyableFootprints(_device, &rd, 0, 1, 0, null, &numRows, &rowPitch, &total);
            return rowPitch;
        }

        // ================= 自检 =================

        /// <summary>
        /// 上下文自检：创建 RT → 清屏 → 拷到 READBACK → 回读。
        /// 只用来验证设备/队列/围栏/资源/描述符这条链是否成立，不参与材质渲染。
        /// dst 为 BGRA8888，尺寸 w×h，行距 dstPitch；返回 false 表示链路某处失败。
        /// </summary>
        public static bool SelfTestClear(int w, int h, float r, float g, float b, float a, byte* dst, int dstPitch)
            => SelfTestClear(w, h, r, g, b, a, dst, dstPitch, DXGI_FORMAT_B8G8R8A8_UNORM);

        /// <summary>
        /// 同上，可指定目标格式。传 _UNORM_SRGB 时清屏色仍按线性给，硬件负责编码 ——
        /// 这条正好用来验证 sRGB 写回通路（clear 0.5 → 字节 188，而不是 128）。
        /// </summary>
        public static bool SelfTestClear(int w, int h, float r, float g, float b, float a, byte* dst, int dstPitch, int format)
        {
            if (!EnsureInit()) return false;
            if (w <= 0 || h <= 0) return false;

            IntPtr rt = IntPtr.Zero, readback = IntPtr.Zero, heap = IntPtr.Zero;
            try
            {
                rt = CreateTexture2D(w, h, format, D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET,
                    D3D12_RESOURCE_STATE_RENDER_TARGET);
                if (rt == IntPtr.Zero) { Fail("创建 RT 失败 / " + DebugState); return false; }

                readback = CreateReadbackBuffer(w, h, format, out uint rowPitch, out uint numRows);
                if (readback == IntPtr.Zero) { Fail("创建 READBACK 缓冲失败 / " + DebugState); return false; }

                heap = CreateRtvHeap(1, out CpuDescriptorHandle rtv);
                if (heap == IntPtr.Zero) { Fail("创建 RTV 堆失败"); return false; }
                CreateRtv(rt, rtv);

                if (!BeginRecording()) return false;
                ClearRenderTarget(rtv, r, g, b, a);
                Transition(rt, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE);
                CopyTextureToBuffer(readback, rt, w, h, format, rowPitch);
                if (!EndRecordingAndWait()) return false;

                if (!ReadbackBuffer(readback, w, h, rowPitch, numRows, dst, dstPitch))
                {
                    Fail("回读失败");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Fail("自检异常：" + ex.Message);
                return false;
            }
            finally
            {
                if (heap != IntPtr.Zero) Marshal.Release(heap);
                if (readback != IntPtr.Zero) Marshal.Release(readback);
                if (rt != IntPtr.Zero) Marshal.Release(rt);
            }
        }
    }
}
