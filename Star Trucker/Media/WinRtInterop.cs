using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SpotifyRadio.Media;

/// <summary>
/// Minimal direct calls into Windows' media-controls API (Windows.Media.Control, the same thing the
/// volume flyout and media keys use), straight through combase.dll. This replaces the C#/WinRT
/// projection, which needed two support DLLs (~25 MB). Only local Windows APIs are used.
///
/// Interface IDs and vtable slots were read from Microsoft's own projection (Microsoft.Windows.SDK.NET)
/// for Windows.Media.Control; IAsyncInfo / IAsyncOperation / IVectorView are fixed WinRT ABI layouts.
/// Slots 0-5 of every WinRT interface are IUnknown (3) + IInspectable (3).
/// PlaybackInfo / PlaybackControls slots (Info_PlaybackStatus 7, Info_Controls 6, Controls_IsNextEnabled 12,
/// Controls_IsPreviousEnabled 13) were checked against Windows.Media.winmd: method order of the interface, first method = slot 6.
/// </summary>
internal static unsafe class WinRt
{
    public const string ManagerClass = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";

    public static readonly Guid IID_ManagerStatics = new("2050C4EE-11A0-57DE-AED7-C97C70338245");
    public static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    // IGlobalSystemMediaTransportControlsSessionManagerStatics
    public const int Statics_RequestAsync = 6;
    // IGlobalSystemMediaTransportControlsSessionManager
    public const int Manager_GetSessions = 7;
    // IGlobalSystemMediaTransportControlsSession
    public const int Session_SourceAppUserModelId = 6;
    public const int Session_TryGetMediaPropertiesAsync = 7;
    public const int Session_GetPlaybackInfo = 9;
    public const int Session_TryPlayAsync = 10;
    public const int Session_TryPauseAsync = 11;
    public const int Session_TrySkipNextAsync = 16;
    public const int Session_TrySkipPreviousAsync = 17;
    public const int Session_TryTogglePlayPauseAsync = 20;
    // IGlobalSystemMediaTransportControlsSessionMediaProperties
    public const int Props_Title = 6;
    public const int Props_Artist = 9;
    // IGlobalSystemMediaTransportControlsSessionPlaybackInfo
    public const int Info_PlaybackStatus = 7;
    // GlobalSystemMediaTransportControlsSessionPlaybackStatus: Closed 0, Opened 1, Changing 2, Stopped 3, Playing 4, Paused 5
    public const int PlaybackStatus_Stopped = 3;
    public const int PlaybackStatus_Playing = 4;
    public const int PlaybackStatus_Paused = 5;
    public const int Info_Controls = 6;
    // IGlobalSystemMediaTransportControlsSessionPlaybackControls (what the app offers right now)
    public const int Controls_IsNextEnabled = 12;
    public const int Controls_IsPreviousEnabled = 13;
    // IAsyncInfo
    private const int AsyncInfo_Status = 7;
    private const int AsyncInfo_Cancel = 9;
    private const int AsyncStatus_Started = 0, AsyncStatus_Completed = 1;
    // IAsyncOperation<T>
    private const int AsyncOp_GetResults = 8;
    // IVectorView<T>
    public const int Vector_GetAt = 6;
    public const int Vector_Size = 7;

    [DllImport("combase.dll")] public static extern int RoInitialize(int initType);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr classId, in Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] private static extern char* WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    private static void* Slot(IntPtr obj, int slot) => (*(void***)obj)[slot];

    public static int GetPtr(IntPtr obj, int slot, out IntPtr result)
    {
        IntPtr r = IntPtr.Zero;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(obj, slot))(obj, &r);
        result = r;
        return hr;
    }

    public static int GetInt(IntPtr obj, int slot, out int result)
    {
        int r = 0;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(obj, slot))(obj, &r);
        result = r;
        return hr;
    }

    /// <summary>A WinRT boolean getter (one byte).</summary>
    public static int GetBool(IntPtr obj, int slot, out bool result)
    {
        byte b = 0;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(obj, slot))(obj, &b);
        result = b != 0;
        return hr;
    }

    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");

    /// <summary>The object's identity: its IUnknown pointer. Interface pointers of the same object give the same value (valid while one is held).</summary>
    public static IntPtr Identity(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return IntPtr.Zero;
        var iid = IID_IUnknown;
        if (Marshal.QueryInterface(obj, ref iid, out var unk) < 0) return IntPtr.Zero;
        Marshal.Release(unk);
        return unk;
    }

    public static int GetAt(IntPtr vector, uint index, out IntPtr item)
    {
        IntPtr r = IntPtr.Zero;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(vector, Vector_GetAt))(vector, index, &r);
        item = r;
        return hr;
    }

    private static int CallNoArgs(IntPtr obj, int slot) => ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(obj, slot))(obj);

    /// <summary>Reads a string property (HSTRING getter) and frees the HSTRING.</summary>
    public static string GetString(IntPtr obj, int slot)
    {
        if (GetPtr(obj, slot, out var h) < 0 || h == IntPtr.Zero) return "";
        try
        {
            char* p = WindowsGetStringRawBuffer(h, out uint len);
            return p == null ? "" : new string(p, 0, (int)len);
        }
        finally { WindowsDeleteString(h); }
    }

    public static void Release(ref IntPtr p)
    {
        if (p != IntPtr.Zero) Marshal.Release(p);
        p = IntPtr.Zero;
    }

    public static IntPtr GetActivationFactory(string className, Guid iid)
    {
        Check(WindowsCreateString(className, className.Length, out var h), "WindowsCreateString");
        try
        {
            Check(RoGetActivationFactory(h, iid, out var factory), "RoGetActivationFactory");
            return factory;
        }
        finally { WindowsDeleteString(h); }
    }

    /// <summary>
    /// Starts an async WinRT call (a method returning IAsyncOperation&lt;T&gt;), waits for it, and returns its
    /// IAsyncOperation pointer ready for GetResults*. Throws on failure or timeout.
    /// </summary>
    public static IntPtr StartAndWait(IntPtr obj, int slot, int timeoutMs, string what)
    {
        Check(GetPtr(obj, slot, out var op), what);
        if (op == IntPtr.Zero) throw new InvalidOperationException(what + " returned nothing");
        try
        {
            Wait(op, timeoutMs, what);
            return op;
        }
        catch
        {
            Release(ref op);
            throw;
        }
    }

    /// <summary>IAsyncOperation&lt;interface&gt;.GetResults; releases the operation.</summary>
    public static IntPtr ResultPtr(ref IntPtr op)
    {
        try
        {
            Check(GetPtr(op, AsyncOp_GetResults, out var r), "GetResults");
            return r;
        }
        finally { Release(ref op); }
    }

    /// <summary>IAsyncOperation&lt;bool&gt;.GetResults (a WinRT boolean is one byte); releases the operation.</summary>
    public static bool ResultBool(ref IntPtr op)
    {
        try
        {
            byte b = 0;
            IntPtr o = op;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(o, AsyncOp_GetResults))(o, &b);
            Check(hr, "GetResults");
            return b != 0;
        }
        finally { Release(ref op); }
    }

    private static void Wait(IntPtr op, int timeoutMs, string what)
    {
        var iid = IID_IAsyncInfo;
        Check(Marshal.QueryInterface(op, ref iid, out var info), "IAsyncInfo");
        try
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                Check(GetInt(info, AsyncInfo_Status, out int status), "IAsyncInfo.Status");
                if (status == AsyncStatus_Completed) return;
                if (status != AsyncStatus_Started) throw new InvalidOperationException($"{what} failed (status {status})");
                if (sw.ElapsedMilliseconds > timeoutMs)
                {
                    CallNoArgs(info, AsyncInfo_Cancel);
                    throw new TimeoutException(what + " timed out");
                }
                Thread.Sleep(sw.ElapsedMilliseconds < 20 ? 1 : 5);
            }
        }
        finally { Marshal.Release(info); }
    }

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed (0x{hr:X8})", hr);
    }
}
