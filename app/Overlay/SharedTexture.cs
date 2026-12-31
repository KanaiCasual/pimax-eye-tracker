using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;

namespace DreamAirEye.Overlay
{
    /// <summary>
    /// A D3D11 BGRA texture that SteamVR reads directly (SetOverlayTexture). Updating it costs one UpdateSubresource on
    /// this process's own device, instead of piping every pixel to the compositor as SetOverlayRaw does. Created with
    /// D3D11_RESOURCE_MISC_SHARED so the compositor can open it. Each texture is written from one thread at a time.
    /// 1.1.37: two textures, used in turn. Rewriting the one texture SteamVR was reading flickered on every refresh (the
    /// compositor could sample it mid-copy); now each update goes into the one not on screen, and handing SteamVR a different
    /// texture each time also makes its dashboard show new content at once (why the dashboard used SetOverlayRaw before).
    /// 2.2.0: an update can carry only the areas that changed (the dashboard tab): the texture not on screen first gets a GPU
    /// copy of the one on screen, then those areas.
    /// 2026-12-09: every SharedTexture in the process shares one Direct3D 11 device, made with the first texture and released
    /// with the last, so none is held while every overlay is off. A device of its own cost each texture about 16 MB of VRAM over
    /// its pixels (GPU Process Memory\Local Usage, RTX 5090): the FPS counter's two 220 × 84 textures (150 KB) took 16 MB, and the
    /// OSD, FPS counter, dashboard tab, calibration dot and FOV preview together 93 MB, of which 27 MB were pixels. The overlay
    /// thread and the dashboard thread both write textures, and SteamVR's client may use a texture's device while it takes the
    /// texture, so the device is multithread-protected and each update holds one lock. A device the driver removed (a reset) is
    /// let go for new textures; those already made on it keep it until they are disposed.
    /// </summary>
    public sealed class SharedTexture : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Desc { public uint Width, Height, MipLevels, ArraySize; public int Format; public uint SampleCount, SampleQuality; public int Usage; public uint BindFlags, CpuAccess, MiscFlags; }

        [DllImport("d3d11.dll")]
        static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr levels, uint levelCount, uint sdkVersion, out IntPtr device, out int level, out IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int QueryInterfaceFn(IntPtr unknown, ref Guid iid, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint AddRefFn(IntPtr unknown);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint ReleaseFn(IntPtr unknown);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateTexture2DFn(IntPtr device, ref Desc desc, IntPtr initial, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void UpdateSubresourceFn(IntPtr context, IntPtr resource, uint subresource, IntPtr box, IntPtr data, uint rowPitch, uint depthPitch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void CopyResourceFn(IntPtr context, IntPtr destination, IntPtr source);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void FlushFn(IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int SetMultithreadProtectedFn(IntPtr multithread, int on);
        [StructLayout(LayoutKind.Sequential)] struct Box { public uint Left, Top, Front, Right, Bottom, Back; }

        // vtable slots: IUnknown::QueryInterface = 0, AddRef = 1, Release = 2; ID3D11Device::CreateTexture2D = 5;
        // ID3D11DeviceContext::CopyResource = 47, UpdateSubresource = 48, Flush = 111; ID3D10Multithread::SetMultithreadProtected = 5.
        const int SlotQueryInterface = 0, SlotAddRef = 1, SlotRelease = 2, SlotCreateTexture2D = 5, SlotCopyResource = 47, SlotUpdateSubresource = 48, SlotFlush = 111,
            SlotSetMultithreadProtected = 5;
        const int DriverHardware = 1, BgraSupport = 0x20, SdkVersion = 7, FormatB8G8R8A8 = 87, BindShaderResource = 8, MiscShared = 2;
        const int DeviceRemoved = unchecked((int)0x887A0005), DeviceReset = unchecked((int)0x887A0007);
        static readonly Guid MultithreadId = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"); // ID3D10Multithread

        // The device new textures are made on, with its immediate context, while any texture is alive (live); each texture holds
        // its own reference to the device it was made on. gate guards these and every use of a context.
        static readonly object gate = new object();
        static IntPtr sharedDevice, sharedContext; static int live;

        IntPtr device, context; readonly IntPtr[] textures = new IntPtr[2]; int current; bool written;
        readonly UpdateSubresourceFn update; readonly CopyResourceFn copy; readonly FlushFn flush;
        public int Width { get; }
        public int Height { get; }
        /// <summary>The texture written last, to hand to SteamVR.</summary>
        public IntPtr Handle => textures[current];

        SharedTexture(int w, int h, IntPtr device, IntPtr context)
        {
            Width = w; Height = h; this.device = device; this.context = context;
            Slot<AddRefFn>(device, SlotAddRef)(device); Slot<AddRefFn>(context, SlotAddRef)(context); live++;
            update = Slot<UpdateSubresourceFn>(context, SlotUpdateSubresource); copy = Slot<CopyResourceFn>(context, SlotCopyResource); flush = Slot<FlushFn>(context, SlotFlush);
        }

        static void Release(IntPtr unknown) => Slot<ReleaseFn>(unknown, SlotRelease)(unknown);

        static T Slot<T>(IntPtr com, int index) where T : class =>
            Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(com), index * IntPtr.Size), typeof(T)) as T;

        /// <summary>Null (with the reason) when Direct3D 11 is unavailable; the caller then falls back to SetOverlayRaw.</summary>
        public static SharedTexture TryCreate(int width, int height, out string reason)
        {
            lock (gate)
            {
                var t = Make(width, height, out reason, out int hr);
                if (t == null && (hr == DeviceRemoved || hr == DeviceReset)) { LetGoOfDevice(); t = Make(width, height, out reason, out hr); }
                return t;
            }
        }

        /// <summary>A texture on the shared device, made first if there is none (inside gate).</summary>
        static SharedTexture Make(int width, int height, out string reason, out int hr)
        {
            reason = "";
            if (sharedDevice == IntPtr.Zero)
            {
                hr = D3D11CreateDevice(IntPtr.Zero, DriverHardware, IntPtr.Zero, BgraSupport, IntPtr.Zero, 0, SdkVersion, out sharedDevice, out _, out sharedContext);
                if (hr < 0) { sharedDevice = sharedContext = IntPtr.Zero; reason = "Direct3D 11 device creation failed (0x" + hr.ToString("X8") + ")."; return null; }
                Protect(sharedDevice);
            }
            var t = new SharedTexture(width, height, sharedDevice, sharedContext);
            var desc = new Desc { Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = FormatB8G8R8A8, SampleCount = 1, BindFlags = BindShaderResource, MiscFlags = MiscShared };
            for (int i = 0; i < 2; i++)
            {
                hr = Slot<CreateTexture2DFn>(t.device, SlotCreateTexture2D)(t.device, ref desc, IntPtr.Zero, out t.textures[i]);
                if (hr < 0) { reason = "Direct3D 11 texture creation failed (0x" + hr.ToString("X8") + ")."; t.Dispose(); return null; }
            }
            hr = 0;
            return t;
        }

        /// <summary>Lets the runtime serialise each call on the device's immediate context (ID3D10Multithread), for SteamVR's
        /// client, which may use it from either thread while it takes a texture.</summary>
        static void Protect(IntPtr device)
        {
            var id = MultithreadId;
            if (Slot<QueryInterfaceFn>(device, SlotQueryInterface)(device, ref id, out var multithread) < 0 || multithread == IntPtr.Zero) return;
            Slot<SetMultithreadProtectedFn>(multithread, SlotSetMultithreadProtected)(multithread, 1);
            Release(multithread);
        }

        /// <summary>The shared device is let go of: the last texture was disposed, or the driver removed it (inside gate).</summary>
        static void LetGoOfDevice()
        {
            if (sharedContext != IntPtr.Zero) Release(sharedContext);
            if (sharedDevice != IntPtr.Zero) Release(sharedDevice);
            sharedDevice = sharedContext = IntPtr.Zero;
        }

        /// <summary>Copies premultiplied BGRA pixels (top row first) into the texture not on screen, submits the copy and makes it current.</summary>
        public void Update(byte[] bgra)
        {
            var pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try { Update(pin.AddrOfPinnedObject(), Width * 4, null); }
            finally { pin.Free(); }
        }

        /// <summary>
        /// 2.2.0: copies the areas of a full image (premultiplied BGRA, top row first, stride bytes per row) into the texture not
        /// on screen and makes it current. That texture first gets a copy of the one on screen, so it also carries every earlier
        /// change. areas null (and the first update): the whole image.
        /// </summary>
        public void Update(IntPtr image, int stride, IReadOnlyList<Int32Rect> areas)
        {
            lock (gate) Write(image, stride, areas);
        }

        void Write(IntPtr image, int stride, IReadOnlyList<Int32Rect> areas)
        {
            int next = 1 - current;
            if (areas == null || !written) update(context, textures[next], 0, IntPtr.Zero, image, (uint)stride, 0);
            else
            {
                copy(context, textures[next], textures[current]);
                var box = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Box)));
                try
                {
                    foreach (var a in areas)
                    {
                        Marshal.StructureToPtr(new Box { Left = (uint)a.X, Top = (uint)a.Y, Right = (uint)(a.X + a.Width), Bottom = (uint)(a.Y + a.Height), Back = 1 }, box, false);
                        update(context, textures[next], 0, box, image + a.Y * stride + a.X * 4, (uint)stride, 0);
                    }
                }
                finally { Marshal.FreeHGlobal(box); }
            }
            flush(context);
            current = next; written = true;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (device == IntPtr.Zero) return;
                foreach (var p in new[] { textures[0], textures[1], context, device }) if (p != IntPtr.Zero) Release(p);
                textures[0] = textures[1] = context = device = IntPtr.Zero;
                if (--live == 0) LetGoOfDevice();
            }
        }
    }
}
