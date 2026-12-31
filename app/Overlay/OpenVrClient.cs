using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DreamAirEye.Overlay
{
    /// <summary>The SteamVR Input calls the tools in the headset make (OpenVrClient; a fake in the tests).</summary>
    public interface IActionInput
    {
        /// <summary>Makes one action set this application's only active set until its next call. 0 = ok, else SteamVR's input error.</summary>
        int UpdateActionState(ulong set, int priority);
        /// <summary>UpdateActionState with no sets: none of this application's sets stays active.</summary>
        int ReleaseActionSets();
        /// <summary>True on a press since the previous UpdateActionState.</summary>
        bool DigitalPressed(ulong action, out int error);
    }

    /// <summary>
    /// Minimal OpenVR client. Loads SteamVR's own bin\win64\openvr_api.dll and connects as a *background*
    /// application, which never starts SteamVR and never keeps it running. Function-table indices are those of
    /// Valve's generated openvr_api.cs (versions checked at runtime with VR_IsInterfaceVersionValid). Reads poses
    /// and frame timing; writes only SteamVR's own settings the app applies (Motion Smoothing, an application's frame rate limit) and this app's own overlays.
    /// </summary>
    public sealed class OpenVrClient : IDisposable, IActionInput
    {
        public const string SystemVersion = "IVRSystem_026", ChaperoneVersion = "IVRChaperone_004";
        public const int MaxDevices = 64;
        const int ApplicationBackground = 3, InitNoServerForBackgroundApp = 121;
        const int EventQuit = 700, EventDriverRequestedQuit = 704, EventSize = 64; // sizeof(VREvent_t) on Win64
        // IVRSystem_026 function-table indices.
        const int IxGetProjectionRaw = 2, IxGetDeviceToAbsoluteTrackingPose = 12, IxGetTrackedDeviceClass = 20, IxGetBool = 22, IxGetFloat = 23, IxGetInt32 = 24, IxGetString = 28, IxPollNextEvent = 30;
        // IVRChaperone_004.
        const int IxGetPlayAreaRect = 2, IxResetZeroPose = 8;
        public const int PropUserIpdMeters = 2003, PropModelNumber = 1001, PropSerialNumber = 1002, PropRenderModelName = 1003, PropControllerRoleHint = 3007,
            PropIsCharging = 1011, PropBatteryPercentage = 1012, PropProvidesBatteryStatus = 1026,
            // 0.5.56, checked against openvr_driver_interfaces.h: firmware version string and the update flags.
            PropTrackingFirmwareVersion = 1006, PropFirmwareUpdateAvailable = 1014, PropFirmwareManualUpdate = 1015, PropFirmwareForceUpdateRequired = 1032;

        [StructLayout(LayoutKind.Sequential)]
        public struct TrackedDevicePose
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)] public float[] Matrix; // 3x4 row-major device-to-standing
            public float VX, VY, VZ;
            public float AX, AY, AZ;
            public int TrackingResult; // 200 = Running_OK
            [MarshalAs(UnmanagedType.I1)] public bool PoseIsValid;
            [MarshalAs(UnmanagedType.I1)] public bool DeviceIsConnected;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void GetPosesFn(int origin, float predicted, [In, Out] TrackedDevicePose[] poses, uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetClassFn(uint index);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetInt32Fn(uint index, int prop, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool GetBoolFn(uint index, int prop, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate float GetFloatFn(uint index, int prop, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint GetStringFn(uint index, int prop, StringBuilder value, uint size, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool PollEventFn(IntPtr evt, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool GetRectFn(IntPtr quad);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ResetZeroFn(int origin);
        readonly ResetZeroFn resetZero;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ProjectionRawFn(int eye, ref float left, ref float right, ref float top, ref float bottom);
        readonly ProjectionRawFn projectionRaw;
        /// <summary>0.5.65: one eye's projection tangents {left, right, top, bottom} as the headset reports them (left and top negative).</summary>
        public float[] ProjectionRaw(int eye) { if (!open) return null; float l = 0, r = 0, t = 0, b = 0; projectionRaw(eye, ref l, ref r, ref t, ref b); return new[] { l, r, t, b }; }
        /// <summary>SteamVR's "reset seated position": games using the seated origin see the current head pose as centre.</summary>
        public bool ResetSeatedZeroPose() { if (!open || resetZero == null) return false; resetZero(0); return true; }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)] static extern uint VR_InitInternal2(ref int error, int type, [MarshalAs(UnmanagedType.LPStr)] string startupInfo);
        [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)] static extern void VR_ShutdownInternal();
        [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] static extern bool VR_IsInterfaceVersionValid([MarshalAs(UnmanagedType.LPStr)] string version);
        [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr VR_GetGenericInterface([MarshalAs(UnmanagedType.LPStr)] string version, ref int error);

        static IntPtr module;
        readonly GetPosesFn getPoses; readonly GetClassFn getClass; readonly GetInt32Fn getInt32; readonly GetBoolFn getBool; readonly GetFloatFn getFloat; readonly GetStringFn getString; readonly PollEventFn pollEvent; readonly GetRectFn getRect;
        readonly IntPtr eventBuffer = Marshal.AllocHGlobal(EventSize), quadBuffer = Marshal.AllocHGlobal(48), activeSet = Marshal.AllocHGlobal(32);
        readonly TrackedDevicePose[] poses = new TrackedDevicePose[MaxDevices];
        bool open = true;

        OpenVrClient(IntPtr system, IntPtr chaperone)
        {
            getPoses = Fn<GetPosesFn>(system, IxGetDeviceToAbsoluteTrackingPose);
            projectionRaw = Fn<ProjectionRawFn>(system, IxGetProjectionRaw);
            getClass = Fn<GetClassFn>(system, IxGetTrackedDeviceClass);
            getInt32 = Fn<GetInt32Fn>(system, IxGetInt32);
            getBool = Fn<GetBoolFn>(system, IxGetBool);
            getFloat = Fn<GetFloatFn>(system, IxGetFloat);
            getString = Fn<GetStringFn>(system, IxGetString);
            pollEvent = Fn<PollEventFn>(system, IxPollNextEvent);
            if (chaperone != IntPtr.Zero) { getRect = Fn<GetRectFn>(chaperone, IxGetPlayAreaRect); resetZero = Fn<ResetZeroFn>(chaperone, IxResetZeroPose); }
            for (int i = 0; i < poses.Length; i++) poses[i].Matrix = new float[12];
        }

        static T Fn<T>(IntPtr table, int index) where T : class =>
            Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, index * IntPtr.Size), typeof(T)) as T;

        /// <summary>Connects if SteamVR is running. Returns null with a reason otherwise; never launches SteamVR.</summary>
        public static OpenVrClient TryConnect(string steamVrRuntime, out string reason)
        {
            reason = "";
            string dll = Path.Combine(steamVrRuntime ?? "", "bin", "win64", "openvr_api.dll");
            if (module == IntPtr.Zero)
            {
                if (!File.Exists(dll)) { reason = "SteamVR's openvr_api.dll was not found, so live positions are unavailable."; return null; }
                module = LoadLibraryEx(dll, IntPtr.Zero, 8);
                if (module == IntPtr.Zero) { reason = "Could not load SteamVR's openvr_api.dll (Windows error " + Marshal.GetLastWin32Error() + ")."; return null; }
            }
            int error = 0;
            VR_InitInternal2(ref error, ApplicationBackground, null);
            if (error == InitNoServerForBackgroundApp) { reason = "SteamVR is not running."; return null; }
            if (error != 0) { reason = "SteamVR refused the connection (OpenVR error " + error + ")."; return null; }
            if (!VR_IsInterfaceVersionValid(SystemVersion))
            {
                VR_ShutdownInternal();
                reason = "This SteamVR version does not provide " + SystemVersion + "; the play area view needs an update.";
                return null;
            }
            IntPtr system = VR_GetGenericInterface("FnTable:" + SystemVersion, ref error);
            if (system == IntPtr.Zero || error != 0) { VR_ShutdownInternal(); reason = "SteamVR did not provide its system interface (error " + error + ")."; return null; }
            int chapError = 0;
            IntPtr chaperone = VR_IsInterfaceVersionValid(ChaperoneVersion) ? VR_GetGenericInterface("FnTable:" + ChaperoneVersion, ref chapError) : IntPtr.Zero;
            var client = new OpenVrClient(system, chapError == 0 ? chaperone : IntPtr.Zero);
            client.LoadOptionalInterfaces();
            return client;
        }

        public bool Open => open;

        // ------------------------------------------------------------ settings, overlays, frame timing (0.5.4)
        // Function-table indices from Valve's openvr_api.cs (IVRSettings_003, IVROverlay_028, IVRCompositor_029).

        public const string SettingsVersion = "IVRSettings_003", OverlayVersion = "IVROverlay_028", CompositorVersion = "IVRCompositor_029";
        const int StSetBool = 1, StSetInt32 = 2, StSetFloat = 3, StSetString = 4;
        const int OvCreate = 1, OvDestroy = 3, OvSetFlag = 11, OvSetAlpha = 16, OvSetSortOrder = 20, OvSetWidth = 22, OvSetDeviceRelative = 35,
            OvShow = 43, OvHide = 44, OvPollEvent = 48, OvSetInputMethod = 50, OvSetMouseScale = 52, OvSetRaw = 62, OvSetFromFile = 63,
            OvCreateDashboard = 67, OvIsDashboardVisible = 68, OvIsActiveDashboard = 69;
        const int CoGetFrameTimings = 11, CoGetCumulativeStats = 13;
        /// <summary>sizeof(Compositor_FrameTiming) and sizeof(Compositor_CumulativeStats) on Win64 (8-byte packing).</summary>
        public const int FrameTimingSize = 192, CumulativeStatsSize = 112;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetBoolFn(IntPtr section, IntPtr key, [MarshalAs(UnmanagedType.I1)] bool value, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetInt32Fn(IntPtr section, IntPtr key, int value, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetFloatFn(IntPtr section, IntPtr key, float value, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void SetStringFn(IntPtr section, IntPtr key, IntPtr value, ref int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvCreateFn(IntPtr key, IntPtr name, ref ulong handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvCreateDashboardFn(IntPtr key, IntPtr name, ref ulong main, ref ulong thumbnail);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvHandleFn(ulong handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvFlagFn(ulong handle, int flag, [MarshalAs(UnmanagedType.I1)] bool on);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvFloatFn(ulong handle, float value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvUIntFn(ulong handle, uint value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvDeviceRelativeFn(ulong handle, uint device, [In] float[] matrix34);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool OvPollEventFn(ulong handle, IntPtr evt, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvVector2Fn(ulong handle, [In] float[] vector2);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvRawFn(ulong handle, IntPtr buffer, uint width, uint height, uint bytesPerPixel);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvFileFn(ulong handle, IntPtr path);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool OvIsActiveFn(ulong handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint CoTimingsFn(IntPtr timings, uint frames);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void CoStatsFn(IntPtr stats, uint size);

        IntPtr settingsTable, overlayTable, compositorTable, inputTable, applicationsTable;
        public bool HasInput => open && inputTable != IntPtr.Zero;
        public bool HasSettings => open && settingsTable != IntPtr.Zero;
        public bool HasOverlay => open && overlayTable != IntPtr.Zero;
        public bool HasCompositor => open && compositorTable != IntPtr.Zero;

        void LoadOptionalInterfaces()
        {
            settingsTable = Optional(SettingsVersion); overlayTable = Optional(OverlayVersion); compositorTable = Optional(CompositorVersion); inputTable = Optional(InputVersion);
            applicationsTable = Optional(ApplicationsVersion);
        }

        // ------------------------------------------------------------ the running game: IVRApplications_007 function table (openvr_api.cs,
        // SteamVR 1.16 to 2.x): 5 GetApplicationKeyByProcessId, 29 GetCurrentSceneProcessId.
        public const string ApplicationsVersion = "IVRApplications_007";
        const int ApKeyByProcessId = 5, ApSceneProcessId = 29;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ApKeyFn(uint processId, StringBuilder key, uint size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint ApProcessFn();

        /// <summary>2.2.0: the scene application's process id; 0 while SteamVR has none (neither a game nor SteamVR Home).</summary>
        public uint SceneProcessId() => open && applicationsTable != IntPtr.Zero ? Fn<ApProcessFn>(applicationsTable, ApSceneProcessId)() : 0;

        /// <summary>The scene application's key (e.g. "steam.app.223750"), the section of its per-game SteamVR settings; "" when no game runs.</summary>
        public string SceneApplicationKey()
        {
            uint pid = SceneProcessId();
            if (pid == 0) return "";
            var key = new StringBuilder(128); // k_unMaxApplicationKeyLength
            return Fn<ApKeyFn>(applicationsTable, ApKeyByProcessId)(pid, key, (uint)key.Capacity) == 0 ? key.ToString() : "";
        }

        static IntPtr Optional(string version)
        {
            if (!VR_IsInterfaceVersionValid(version)) return IntPtr.Zero;
            int error = 0; IntPtr p = VR_GetGenericInterface("FnTable:" + version, ref error);
            return error == 0 ? p : IntPtr.Zero;
        }

        // ------------------------------------------------------------ SteamVR Input (0.5.30), IVRInput_010 function table:
        // 0 SetActionManifestPath, 1 GetActionSetHandle, 2 GetActionHandle, 4 UpdateActionState, 5 GetDigitalActionData.
        public const string InputVersion = "IVRInput_010";
        const int InSetManifest = 0, InGetActionSet = 1, InGetAction = 2, InUpdate = 4, InGetDigital = 5;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InPathFn(IntPtr path);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InHandleFn(IntPtr name, ref ulong handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InUpdateFn(IntPtr sets, uint setSize, uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InDigitalFn(ulong action, IntPtr data, uint size, ulong restrictToDevice);

        public int SetActionManifest(string path)
        {
            if (!HasInput) return -1;
            IntPtr p = Utf8(path); try { return Fn<InPathFn>(inputTable, InSetManifest)(p); } finally { Marshal.FreeHGlobal(p); }
        }

        public int GetActionHandle(string name, bool set, out ulong handle)
        {
            handle = 0; if (!HasInput) return -1;
            IntPtr p = Utf8(name); try { return Fn<InHandleFn>(inputTable, set ? InGetActionSet : InGetAction)(p, ref handle); } finally { Marshal.FreeHGlobal(p); }
        }

        /// <summary>
        /// Makes one action set this application's only active set (VRActiveActionSet_t: set, restrict, secondary, padding,
        /// priority = 32 bytes). SteamVR keeps it active, at that priority, until this application's next call.
        /// </summary>
        public int UpdateActionState(ulong set, int priority)
        {
            if (!HasInput) return -1;
            Marshal.WriteInt64(activeSet, 0, (long)set); Marshal.WriteInt64(activeSet, 8, 0); Marshal.WriteInt64(activeSet, 16, 0); Marshal.WriteInt32(activeSet, 24, 0); Marshal.WriteInt32(activeSet, 28, priority);
            return Fn<InUpdateFn>(inputTable, InUpdate)(activeSet, 32, 1);
        }

        /// <summary>UpdateActionState with a count of 0 (and a valid array pointer): no set of this application stays active.</summary>
        public int ReleaseActionSets() => HasInput ? Fn<InUpdateFn>(inputTable, InUpdate)(activeSet, 32, 0) : -1;

        /// <summary>InputDigitalActionData_t (24 bytes: bActive @0, activeOrigin @8, bState @16, bChanged @17, fUpdateTime @20). True on a press (state on and changed).</summary>
        public bool DigitalPressed(ulong action, out int error)
        {
            error = -1; if (!HasInput || action == 0) return false;
            IntPtr d = Marshal.AllocHGlobal(24);
            try
            {
                for (int i = 0; i < 24; i++) Marshal.WriteByte(d, i, 0);
                error = Fn<InDigitalFn>(inputTable, InGetDigital)(action, d, 24, 0);
                return error == 0 && Marshal.ReadByte(d, 0) != 0 && Marshal.ReadByte(d, 16) != 0 && Marshal.ReadByte(d, 17) != 0;
            }
            finally { Marshal.FreeHGlobal(d); }
        }

        /// <summary>Null-terminated UTF-8 copy for OpenVR string parameters; free with Marshal.FreeHGlobal.</summary>
        static IntPtr Utf8(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? ""); var p = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, p, bytes.Length); Marshal.WriteByte(p, bytes.Length, 0); return p;
        }

        /// <summary>Writes one SteamVR setting through vrserver, which applies it in memory and persists it. Returns the OpenVR settings error (0 = ok).</summary>
        public int SetSetting(string section, string key, object value)
        {
            if (!HasSettings) return -1;
            IntPtr s = Utf8(section), k = Utf8(key), v = IntPtr.Zero; int error = 0;
            try
            {
                switch (value)
                {
                    case bool b: Fn<SetBoolFn>(settingsTable, StSetBool)(s, k, b, ref error); break;
                    case int i: Fn<SetInt32Fn>(settingsTable, StSetInt32)(s, k, i, ref error); break;
                    case string str: v = Utf8(str); Fn<SetStringFn>(settingsTable, StSetString)(s, k, v, ref error); break;
                    default: Fn<SetFloatFn>(settingsTable, StSetFloat)(s, k, Convert.ToSingle(value, System.Globalization.CultureInfo.InvariantCulture), ref error); break;
                }
            }
            finally { Marshal.FreeHGlobal(s); Marshal.FreeHGlobal(k); if (v != IntPtr.Zero) Marshal.FreeHGlobal(v); }
            return error;
        }

        public int CreateOverlay(string key, string name, out ulong handle)
        {
            handle = 0; if (!HasOverlay) return -1;
            IntPtr k = Utf8(key), n = Utf8(name);
            try { return Fn<OvCreateFn>(overlayTable, OvCreate)(k, n, ref handle); } finally { Marshal.FreeHGlobal(k); Marshal.FreeHGlobal(n); }
        }

        public int CreateDashboardOverlay(string key, string name, out ulong main, out ulong thumbnail)
        {
            main = thumbnail = 0; if (!HasOverlay) return -1;
            IntPtr k = Utf8(key), n = Utf8(name);
            try { return Fn<OvCreateDashboardFn>(overlayTable, OvCreateDashboard)(k, n, ref main, ref thumbnail); } finally { Marshal.FreeHGlobal(k); Marshal.FreeHGlobal(n); }
        }

        public int DestroyOverlay(ulong h) => HasOverlay ? Fn<OvHandleFn>(overlayTable, OvDestroy)(h) : -1;
        public int ShowOverlay(ulong h) => HasOverlay ? Fn<OvHandleFn>(overlayTable, OvShow)(h) : -1;
        public int HideOverlay(ulong h) => HasOverlay ? Fn<OvHandleFn>(overlayTable, OvHide)(h) : -1;
        public int SetOverlayFlag(ulong h, int flag, bool on) => HasOverlay ? Fn<OvFlagFn>(overlayTable, OvSetFlag)(h, flag, on) : -1;
        public int SetOverlayAlpha(ulong h, float a) => HasOverlay ? Fn<OvFloatFn>(overlayTable, OvSetAlpha)(h, a) : -1;
        public int SetOverlaySortOrder(ulong h, uint order) => HasOverlay ? Fn<OvUIntFn>(overlayTable, OvSetSortOrder)(h, order) : -1;
        public int SetOverlayWidthInMeters(ulong h, float m) => HasOverlay ? Fn<OvFloatFn>(overlayTable, OvSetWidth)(h, m) : -1;
        /// <summary>0.5.74: places the overlay in the room (origin 1 = standing universe) with a 3×4 row-major transform.</summary>
        public int SetOverlayTransformAbsolute(ulong h, int origin, float[] matrix34) => HasOverlay ? Fn<OvAbsoluteFn>(overlayTable, OvSetAbsolute)(h, origin, matrix34) : -1;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvAbsoluteFn(ulong handle, int origin, [In] float[] matrix34);
        const int OvSetAbsolute = 33;
        /// <summary>Places the overlay relative to a tracked device (0 = headset) with a 3×4 row-major transform.</summary>
        public int SetOverlayTransformDeviceRelative(ulong h, uint device, float[] matrix34) => HasOverlay ? Fn<OvDeviceRelativeFn>(overlayTable, OvSetDeviceRelative)(h, device, matrix34) : -1;
        /// <summary>1 = mouse input (laser pointer events).</summary>
        public int SetOverlayInputMethod(ulong h, uint method) => HasOverlay ? Fn<OvUIntFn>(overlayTable, OvSetInputMethod)(h, method) : -1;
        public int SetOverlayMouseScale(ulong h, float width, float height) => HasOverlay ? Fn<OvVector2Fn>(overlayTable, OvSetMouseScale)(h, new[] { width, height }) : -1;
        /// <summary>RGBA, 4 bytes per pixel, top row first.</summary>
        public int SetOverlayRaw(ulong h, IntPtr rgba, int width, int height) => HasOverlay ? Fn<OvRawFn>(overlayTable, OvSetRaw)(h, rgba, (uint)width, (uint)height, 4) : -1;
        [StructLayout(LayoutKind.Sequential)] struct Texture { public IntPtr Handle; public int Type, ColorSpace; }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvTextureFn(ulong handle, ref Texture texture);
        const int OvSetTexture = 60;
        /// <summary>Points the overlay at a D3D11 texture (TextureType_DirectX, colour space auto). SteamVR reads it directly.</summary>
        public int SetOverlayTextureD3D11(ulong h, IntPtr texture)
        {
            if (!HasOverlay) return -1;
            var t = new Texture { Handle = texture, Type = 0, ColorSpace = 0 };
            return Fn<OvTextureFn>(overlayTable, OvSetTexture)(h, ref t);
        }

        public int SetOverlayFromFile(ulong h, string path)
        {
            if (!HasOverlay) return -1; IntPtr p = Utf8(path);
            try { return Fn<OvFileFn>(overlayTable, OvSetFromFile)(h, p); } finally { Marshal.FreeHGlobal(p); }
        }
        public bool IsActiveDashboardOverlay(ulong h) => HasOverlay && Fn<OvIsActiveFn>(overlayTable, OvIsActiveDashboard)(h);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool OvBoolFn();
        public bool IsDashboardVisible() => HasOverlay && Fn<OvBoolFn>(overlayTable, OvIsDashboardVisible)();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OvHapticFn(ulong handle, float seconds, float frequency, float amplitude);
        /// <summary>2.2.0: IVROverlay_028 slot 56 (027's 55: 028 added CreateSubviewOverlay and SetSubviewPosition before it and
        /// dropped HandleControllerOverlayInteractionAsMouse).</summary>
        const int OvLaserHaptic = 56;
        /// <summary>A pulse on the controller whose laser is on the overlay (mouse input only).</summary>
        public int TriggerLaserMouseHapticVibration(ulong h, float seconds, float frequency, float amplitude) =>
            HasOverlay ? Fn<OvHapticFn>(overlayTable, OvLaserHaptic)(h, seconds, frequency, amplitude) : -1;

        /// <summary>Age: seconds the event waited in SteamVR's queue before it was read (2.2.0, for the dashboard's timing).</summary>
        public struct OverlayEvent { public int Type; public float X, Y, Age; public uint Button; }
        readonly IntPtr overlayEvent = Marshal.AllocHGlobal(EventSize);
        /// <summary>Next event for one overlay (VREvent_t: type @0, age @8; mouse 300 move / 301 down / 302 up with x, y, button @16).</summary>
        public bool PollOverlayEvent(ulong h, out OverlayEvent e)
        {
            e = default;
            if (!HasOverlay || !Fn<OvPollEventFn>(overlayTable, OvPollEvent)(h, overlayEvent, EventSize)) return false;
            e.Type = Marshal.ReadInt32(overlayEvent);
            e.Age = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(overlayEvent, 8)), 0);
            e.X = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(overlayEvent, 16)), 0);
            e.Y = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(overlayEvent, 20)), 0);
            e.Button = (uint)Marshal.ReadInt32(overlayEvent, 24);
            return true;
        }

        /// <summary>Fills the buffer with up to n Compositor_FrameTiming records (each FrameTimingSize bytes, m_nSize preset). Returns the count.</summary>
        public uint GetFrameTimings(IntPtr buffer, uint n)
        {
            if (!HasCompositor) return 0;
            for (int i = 0; i < n; i++) Marshal.WriteInt32(buffer, i * FrameTimingSize, FrameTimingSize);
            return Fn<CoTimingsFn>(compositorTable, CoGetFrameTimings)(buffer, n);
        }

        public bool GetCumulativeStats(IntPtr buffer)
        {
            if (!HasCompositor) return false;
            Fn<CoStatsFn>(compositorTable, CoGetCumulativeStats)(buffer, CumulativeStatsSize);
            return true;
        }

        /// <summary>Drains events. Returns false (and disconnects) when SteamVR asks applications to quit.</summary>
        public bool PumpEvents()
        {
            if (!open) return false;
            while (pollEvent(eventBuffer, EventSize))
            {
                int type = Marshal.ReadInt32(eventBuffer);
                if (type == EventQuit || type == EventDriverRequestedQuit) { Dispose(); return false; }
            }
            return true;
        }

        /// <summary>Current poses in the standing (room) universe.</summary>
        public TrackedDevicePose[] Poses()
        {
            if (!open) throw new ObjectDisposedException(nameof(OpenVrClient));
            getPoses(1, 0f, poses, MaxDevices);
            return poses;
        }

        /// <summary>0 invalid, 1 HMD, 2 controller, 3 generic tracker, 4 base station, 5 display redirect.</summary>
        public int DeviceClass(uint index) => open ? getClass(index) : 0;

        public string StringProperty(uint index, int prop)
        {
            if (!open) return "";
            int error = 0; var sb = new StringBuilder(256);
            getString(index, prop, sb, (uint)sb.Capacity, ref error);
            return error == 0 ? sb.ToString() : "";
        }

        public int Int32Property(uint index, int prop) { if (!open) return 0; int error = 0; int v = getInt32(index, prop, ref error); return error == 0 ? v : 0; }

        /// <summary>Bool property, or null when the device does not provide it.</summary>
        public bool? BoolProperty(uint index, int prop) { if (!open) return null; int error = 0; bool v = getBool(index, prop, ref error); return error == 0 ? v : (bool?)null; }

        /// <summary>Float property, or null when the device does not provide it.</summary>
        public float? FloatProperty(uint index, int prop) { if (!open) return null; int error = 0; float v = getFloat(index, prop, ref error); return error == 0 ? v : (float?)null; }

        /// <summary>Chaperone play-area corners (x, z) in the standing universe, or null if not calibrated.</summary>
        public double[] PlayAreaRect()
        {
            if (!open || getRect == null || !getRect(quadBuffer)) return null;
            var f = new float[12]; Marshal.Copy(quadBuffer, f, 0, 12);
            return new double[] { f[0], f[2], f[3], f[5], f[6], f[8], f[9], f[11] };
        }

        public void Dispose()
        {
            if (!open) return;
            open = false;
            try { VR_ShutdownInternal(); } catch { }
            Marshal.FreeHGlobal(eventBuffer); Marshal.FreeHGlobal(quadBuffer); Marshal.FreeHGlobal(overlayEvent); Marshal.FreeHGlobal(activeSet);
        }
    }
}
