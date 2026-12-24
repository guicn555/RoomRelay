using Serilog;
using SonosStreaming.Core.Audio;

namespace SonosStreaming.Core.Audio;

/// <summary>
/// Monitors the default render endpoint's mix format and raises
/// <see cref="FormatChanged"/> when it changes. Uses a 5-second polling
/// loop so it stays in 100% managed code without implementing COM callbacks.
/// </summary>
public sealed class AudioEndpointMonitor : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pollTask;
    private readonly MixFormat? _initialFormat;
    private readonly string? _endpointId;

    public event EventHandler? FormatChanged;

    public AudioEndpointMonitor(string? endpointId, MixFormat? initialFormat)
    {
        _endpointId = endpointId;
        _initialFormat = initialFormat;
        _pollTask = Task.Run(PollLoopAsync);
    }

    private async Task PollLoopAsync()
    {
        int failures = 0;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5000, _cts.Token).ConfigureAwait(false);

                var current = WasapiLoopbackSource.ProbeMixFormat(out var id);
                failures = 0;
                if (_endpointId != id || _initialFormat != current)
                {
                    Log.Information("Audio output changed: {Old} -> {New}", _initialFormat, current);
                    if (!_cts.IsCancellationRequested) FormatChanged?.Invoke(this, EventArgs.Empty);
                    break;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Debug(ex, "Format poll failed");
                // A removed endpoint may never signal the capture event again.
                if (++failures >= 2 && !_cts.IsCancellationRequested)
                {
                    FormatChanged?.Invoke(this, EventArgs.Empty);
                    break;
                }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _pollTask.Wait(TimeSpan.FromSeconds(2));
        _cts.Dispose();
    }
}
