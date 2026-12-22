using System.Runtime.InteropServices;

namespace AudioMixer.Core.Routing;

/// <summary>
/// Windows' own per-app output device: what Settings → Volume mixer → "Output device" for an app sets, and what Sonar
/// uses for its app routing. Windows remembers the choice per app, across restarts. The interface isn't documented: it's
/// the WinRT factory <c>Windows.Media.Internal.AudioPolicyConfig</c>, whose interface id changed at Windows build 21390
/// while its methods stayed where they were. Calls run on a thread-pool (MTA) thread, whatever thread they come from.
/// </summary>
public sealed class AppOutputPolicy : IDisposable
{
    const string ClassName = "Windows.Media.Internal.AudioPolicyConfig";
    static readonly Guid IidSince21390 = new("ab3d4648-e242-459f-b02f-541c70306324");
    static readonly Guid IidBefore21390 = new("2a59116d-6c4f-45e0-a74f-707e3fef9258");

    // Slots in the factory's vtable: IUnknown (3), IInspectable (3), then 19 methods we don't use.
    const int SetSlot = 25;
    const int GetSlot = 26;

    const string DevicePrefix = @"\\?\SWD#MMDEVAPI#";
    const string RenderInterface = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    // Windows' EDataFlow and ERole values.
    const int Render = 0;
    const int RoleConsole = 0;
    const int RoleMultimedia = 1;

    IntPtr _factory;
    readonly Lock _gate = new(); // a call and Dispose never overlap: the factory is released only once no call is using it

    AppOutputPolicy(IntPtr factory) => _factory = factory;

    /// <summary>The factory, for one call made while holding <see cref="_gate"/>.</summary>
    IntPtr Factory => _factory != IntPtr.Zero ? _factory : throw new ObjectDisposedException(nameof(AppOutputPolicy));

    /// <summary>Opens it, or returns null (with why) on a Windows that doesn't have it.</summary>
    public static AppOutputPolicy? TryCreate(out string? error)
    {
        try
        {
            var factory = OnMta(() =>
            {
                var iid = Environment.OSVersion.Version.Build >= 21390 ? IidSince21390 : IidBefore21390;
                var name = HString.Create(ClassName);
                try
                {
                    Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, iid, out var pointer));
                    return pointer;
                }
                finally { HString.Delete(name); }
            });
            error = null;
            return new AppOutputPolicy(factory);
        }
        catch (Exception e)
        {
            error = $"Windows' per-app output setting isn't available: {e.Message}";
            return null;
        }
    }

    /// <summary>
    /// Sends <paramref name="processId"/>'s playback to <paramref name="deviceId"/> (an MMDevice id), or back to the Windows
    /// default with null. Sets the Multimedia and Console roles, as Sonar and Windows' Volume mixer do.
    /// </summary>
    public void SetOutput(int processId, string? deviceId) => OnMta(() =>
    {
        lock (_gate)
            return Set(processId, deviceId);
    });

    int Set(int processId, string? deviceId)
    {
        var device = string.IsNullOrEmpty(deviceId) ? IntPtr.Zero : HString.Create(DevicePrefix + deviceId + RenderInterface);
        try
        {
            foreach (var role in (ReadOnlySpan<int>)[RoleMultimedia, RoleConsole])
                Marshal.ThrowExceptionForHR(CallSet(Factory, (uint)processId, Render, role, device));
        }
        finally { HString.Delete(device); }
        return 0;
    }

    /// <summary>The device <paramref name="processId"/> has been sent to (MMDevice id), or null if it follows the default.</summary>
    public string? GetOutput(int processId) => OnMta(() =>
    {
        lock (_gate)
            return Get(processId);
    });

    string? Get(int processId)
    {
        Marshal.ThrowExceptionForHR(CallGet(Factory, (uint)processId, Render, RoleMultimedia, out var value));
        try
        {
            var text = HString.Read(value);
            if (string.IsNullOrEmpty(text))
                return null;
            if (text.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase))
                text = text[DevicePrefix.Length..];
            if (text.EndsWith(RenderInterface, StringComparison.OrdinalIgnoreCase))
                text = text[..^RenderInterface.Length];
            return text;
        }
        finally { HString.Delete(value); }
    }

    static unsafe int CallSet(IntPtr self, uint processId, int flow, int role, IntPtr device)
    {
        var method = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr, int>)(*(IntPtr**)self)[SetSlot];
        return method(self, processId, flow, role, device);
    }

    static unsafe int CallGet(IntPtr self, uint processId, int flow, int role, out IntPtr device)
    {
        var method = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr*, int>)(*(IntPtr**)self)[GetSlot];
        IntPtr result;
        var hr = method(self, processId, flow, role, &result);
        device = result;
        return hr;
    }

    /// <summary>The factory lives in the multithreaded apartment; the UI thread isn't one.</summary>
    static T OnMta<T>(Func<T> call) =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA ? call() : Task.Run(call).GetAwaiter().GetResult();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_factory == IntPtr.Zero)
                return;
            Marshal.Release(_factory);
            _factory = IntPtr.Zero;
        }
    }

    static class HString
    {
        public static IntPtr Create(string text)
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(text, (uint)text.Length, out var value));
            return value;
        }

        public static void Delete(IntPtr value)
        {
            if (value != IntPtr.Zero)
                WindowsDeleteString(value);
        }

        public static string Read(IntPtr value)
        {
            if (value == IntPtr.Zero)
                return "";
            var buffer = WindowsGetStringRawBuffer(value, out var length);
            return Marshal.PtrToStringUni(buffer, (int)length);
        }

        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        static extern int WindowsCreateString(string text, uint length, out IntPtr value);

        [DllImport("combase.dll")]
        static extern int WindowsDeleteString(IntPtr value);

        [DllImport("combase.dll")]
        static extern IntPtr WindowsGetStringRawBuffer(IntPtr value, out uint length);
    }

    [DllImport("combase.dll")]
    static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);
}
