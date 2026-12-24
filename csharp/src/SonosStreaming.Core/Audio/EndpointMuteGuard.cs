using System.Runtime.InteropServices;
using Serilog;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.Media.Audio.Endpoints;
using Windows.Win32.System.Com;

namespace SonosStreaming.Core.Audio;

// Keep the exact endpoint we muted. The default may change before Stop.
public sealed unsafe class EndpointMuteGuard : IDisposable
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private const uint CLSCTX_INPROC_SERVER = 0x1;

    [DllImport("Ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, in Guid riid, out IntPtr ppv);

    private IAudioEndpointVolume? _mutedVolume;

    public EndpointMuteGuard(string? expectedEndpointId = null)
    {
        var volume = GetDefaultRenderEndpointVolume(expectedEndpointId);
        try
        {
            BOOL wasMuted;
            volume.GetMute(&wasMuted);
            if (wasMuted) return;
            volume.SetMute(true, null);
            _mutedVolume = volume;
            Log.Information("Muted default render endpoint");
        }
        finally
        {
            if (_mutedVolume == null) Marshal.ReleaseComObject(volume);
        }
    }

    public void Restore()
    {
        var volume = Interlocked.Exchange(ref _mutedVolume, null);
        if (volume == null) return;
        try
        {
            BOOL muted;
            volume.GetMute(&muted);
            if (muted) volume.SetMute(false, null);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to restore original render endpoint mute state");
        }
        finally { Marshal.ReleaseComObject(volume); }
    }

    public void Dispose() => Restore();

    /// <summary>
    /// Reads the default render endpoint's current mute state. Used to confirm
    /// that silencing actually took effect rather than inferring it, and
    /// reported in the diagnostics bundle so a "Sonos plays silence" report
    /// carries the endpoint state alongside the captured signal level.
    /// </summary>
    public static bool TryGetDefaultRenderMuteState(out bool muted)
    {
        muted = false;
        try
        {
            var volume = GetDefaultRenderEndpointVolume();
            try
            {
                BOOL value;
                volume.GetMute(&value);
                muted = value;
                return true;
            }
            finally { Marshal.ReleaseComObject(volume); }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not read default render endpoint mute state");
            return false;
        }
    }

    // Returns IAudioEndpointVolume for the default render / multimedia endpoint.
    // Caller owns the returned RCW and must ReleaseComObject it.
    private static IAudioEndpointVolume GetDefaultRenderEndpointVolume(string? expectedEndpointId = null)
    {
        int hr = CoCreateInstance(CLSID_MMDeviceEnumerator, IntPtr.Zero, CLSCTX_INPROC_SERVER, IID_IMMDeviceEnumerator, out var pEnum);
        if (hr < 0) throw Marshal.GetExceptionForHR(hr)!;
        var enumerator = (IMMDeviceEnumerator)Marshal.GetObjectForIUnknown(pEnum);
        Marshal.Release(pEnum);
        try
        {
            enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var device);
            try
            {
                if (expectedEndpointId != null && WasapiLoopbackSource.ReadId(device) != expectedEndpointId)
                    throw new InvalidOperationException("The Windows output changed during startup.");
                var iid = IID_IAudioEndpointVolume;
                device.Activate(&iid, CLSCTX.CLSCTX_INPROC_SERVER, null, out var pVol);
                return (IAudioEndpointVolume)pVol;
            }
            finally { Marshal.ReleaseComObject(device); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }
}
