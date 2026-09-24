using System;
using System.Runtime.InteropServices;

namespace AudioMixer;

public static class PerAppAudioRouting
{
    private const string ClassName = "Windows.Media.Internal.AudioPolicyConfig";
    private static readonly Guid FactoryIid = new Guid("ab3d4648-e242-459f-b02f-541c70306324");
    private const string PersistedPrefix = @"\\?\SWD#MMDEVAPI#";
    private const string PersistedSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    // vtable offsets: IUnknown(3) + IInspectable(3) + 19 interface stubs
    private const int VtableSlotSet = 3 + 3 + 19;
    private const int VtableSlotGet = VtableSlotSet + 1;
    private const int VtableSlotClear = VtableSlotSet + 2;

    private static IntPtr _factory;
    private static bool _factoryLoaded;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int SetDefaultEndpointDelegate(IntPtr pThis, uint processId, int flow, int role, IntPtr deviceIdHstring);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int GetDefaultEndpointDelegate(IntPtr pThis, uint processId, int flow, int role, out IntPtr deviceIdHstring);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int ClearAllDefaultEndpointsDelegate(IntPtr pThis);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    public static bool IsSupported
    {
        get
        {
            EnsureFactory();
            return _factory != IntPtr.Zero;
        }
    }

    public static bool SetDefaultForApp(uint processId, string? endpointId)
    {
        EnsureFactory();
        if (_factory == IntPtr.Zero)
            return false;

        string persisted = endpointId == null ? "" : PersistedPrefix + endpointId + PersistedSuffix;
        IntPtr hString;
        if (WindowsCreateString(persisted, persisted.Length, out hString) != 0)
            return false;

        try
        {
            var set = GetDelegate<SetDefaultEndpointDelegate>(_factory, VtableSlotSet);
            return set(_factory, processId, 0, 0, hString) == 0;
        }
        finally
        {
            WindowsDeleteString(hString);
        }
    }

    public static string? GetDefaultForApp(uint processId)
    {
        EnsureFactory();
        if (_factory == IntPtr.Zero)
            return null;

        var get = GetDelegate<GetDefaultEndpointDelegate>(_factory, VtableSlotGet);
        IntPtr hString;
        if (get(_factory, processId, 0, 0, out hString) != 0 || hString == IntPtr.Zero)
            return null;

        try
        {
            IntPtr raw = WindowsGetStringRawBuffer(hString, out uint length);
            if (length == 0)
                return null;

            string persisted = Marshal.PtrToStringUni(raw, (int)length);
            return persisted.StartsWith(PersistedPrefix, StringComparison.OrdinalIgnoreCase)
                   && persisted.EndsWith(PersistedSuffix, StringComparison.OrdinalIgnoreCase)
                ? persisted.Substring(PersistedPrefix.Length, persisted.Length - PersistedPrefix.Length - PersistedSuffix.Length)
                : null;
        }
        finally
        {
            WindowsDeleteString(hString);
        }
    }

    public static bool ClearAllPerAppOverrides()
    {
        EnsureFactory();
        if (_factory == IntPtr.Zero)
            return false;

        var clear = GetDelegate<ClearAllDefaultEndpointsDelegate>(_factory, VtableSlotClear);
        return clear(_factory) == 0;
    }

    private static void EnsureFactory()
    {
        if (_factoryLoaded)
            return;

        _factoryLoaded = true;
        try
        {
            if (WindowsCreateString(ClassName, ClassName.Length, out IntPtr name) != 0)
                return;

            try
            {
                Guid iid = FactoryIid;
                int hr = RoGetActivationFactory(name, ref iid, out _factory);
                if (hr != 0)
                    _factory = IntPtr.Zero;
            }
            finally
            {
                WindowsDeleteString(name);
            }
        }
        catch
        {
            _factory = IntPtr.Zero;
        }
    }

    private static T GetDelegate<T>(IntPtr factory, int vtableSlot) where T : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(factory);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, vtableSlot * IntPtr.Size));
    }
}