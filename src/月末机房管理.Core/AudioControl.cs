using System.Runtime.InteropServices;

namespace 月末机房管理.Core;

/// <summary>
/// Windows 核心音频（Core Audio）默认播放设备音量控制，无需额外依赖或管理员权限。
/// </summary>
public static class AudioControl
{
    private static readonly Guid IAudioEndpointVolumeGuid = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private const int E_RENDER = 0;
    private const int E_MULTIMEDIA = 1;

    public static bool SetMute(bool mute, out string error)
    {
        error = "";
        try
        {
            var volume = GetEndpointVolume();
            if (volume == null) { error = "找不到默认播放设备"; return false; }
            var ctx = Guid.Empty;
            var hr = volume.SetMute(mute, ref ctx);
            if (hr < 0) { error = $"SetMute 失败 (0x{hr:X8})"; return false; }
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    public static bool SetVolume(int percent, out string error)
    {
        error = "";
        if (percent is < 0 or > 100) { error = "音量必须在 0-100 之间"; return false; }
        try
        {
            var volume = GetEndpointVolume();
            if (volume == null) { error = "找不到默认播放设备"; return false; }
            var ctx = Guid.Empty;
            var hr = volume.SetMasterVolumeLevelScalar(percent / 100f, ref ctx);
            if (hr < 0) { error = $"SetVolume 失败 (0x{hr:X8})"; return false; }
            return true;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    public static bool GetState(out bool muted, out int percent)
    {
        muted = false; percent = 0;
        try
        {
            var volume = GetEndpointVolume();
            if (volume == null) return false;
            volume.GetMute(out muted);
            volume.GetMasterVolumeLevelScalar(out var level);
            percent = (int)Math.Round(level * 100);
            return true;
        }
        catch { return false; }
    }

    private static IAudioEndpointVolume? GetEndpointVolume()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        var hr = enumerator.GetDefaultAudioEndpoint(E_RENDER, E_MULTIMEDIA, out var device);
        if (hr < 0 || device == null) return null;
        var iid = IAudioEndpointVolumeGuid;
        hr = device.Activate(ref iid, 1, IntPtr.Zero, out var obj);
        if (hr < 0) return null;
        return obj as IAudioEndpointVolume;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out int pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute(bool bMute, ref Guid pguidEventContext);
        int GetMute(out bool pbMute);
    }
}
