namespace SonosStreaming.Core.Audio;

public static class AudioDeviceFailure
{
    public static bool IsInvalidated(Exception error) => error.HResult == unchecked((int)0x88890004);

    public static Exception Describe(Exception error) => IsInvalidated(error)
        ? new InvalidOperationException("Windows lost the playback device (0x88890004). Select an active output in Windows Sound settings, then press Start again.", error)
        : error;

    // Reopen the current default once. Never silently switch Windows outputs.
    public static async Task<T> OpenAsync<T>(Func<T> open, CancellationToken ct)
    {
        try { return open(); }
        catch (Exception ex) when (IsInvalidated(ex))
        {
            await Task.Delay(300, ct).ConfigureAwait(false);
            try { return open(); }
            catch (Exception retry) when (IsInvalidated(retry)) { throw Describe(retry); }
        }
    }
}
