#if WINDOWS

using System.Runtime.InteropServices;

namespace CameraTests;

/// <summary>
/// Asks Windows (Core Audio) whether this process is recording from a microphone right now, whoever in the process does it.
/// </summary>
internal static class MicrophoneSessions
{
    /// <summary>
    /// The number of running capture sessions of this process on all active microphones.
    /// </summary>
    public static int Running()
    {
        var running = 0;
        var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")));
        Check(enumerator.EnumAudioEndpoints(1 /* eCapture */, 1 /* active */, out var devices));
        Check(devices.GetCount(out var deviceCount));
        for (uint d = 0; d < deviceCount; d++)
        {
            Check(devices.Item(d, out var device));
            var iid = typeof(IAudioSessionManager2).GUID;
            Check(device.Activate(ref iid, 1 /* CLSCTX_INPROC_SERVER */, 0, out var manager));
            Check(((IAudioSessionManager2)manager).GetSessionEnumerator(out var sessions));
            Check(sessions.GetCount(out var count));
            for (var s = 0; s < count; s++)
            {
                Check(sessions.GetSession(s, out var session));
                Check(session.GetState(out var state));
                Check(session.GetProcessId(out var process));
                if (state == 1 /* active */ && process == Environment.ProcessId)
                    running++;
            }
        }
        return running;
    }

    static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint states, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(nint session, uint flags, out nint control);
        [PreserveSig] int GetSimpleAudioVolume(nint session, uint flags, out nint volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out nint name);
        [PreserveSig] int SetDisplayName(nint name, nint context);
        [PreserveSig] int GetIconPath(out nint path);
        [PreserveSig] int SetIconPath(nint path, nint context);
        [PreserveSig] int GetGroupingParam(out Guid group);
        [PreserveSig] int SetGroupingParam(nint group, nint context);
        [PreserveSig] int RegisterAudioSessionNotification(nint events);
        [PreserveSig] int UnregisterAudioSessionNotification(nint events);
        [PreserveSig] int GetSessionIdentifier(out nint id);
        [PreserveSig] int GetSessionInstanceIdentifier(out nint id);
        [PreserveSig] int GetProcessId(out uint process);
    }
}

#endif
