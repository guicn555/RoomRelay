using SonosStreaming.Core.Audio;
using SonosStreaming.Core.Audio.Dsp;
using SonosStreaming.Core.Network;
using SonosStreaming.Core.State;
using Serilog;
using System.Net;

namespace SonosStreaming.Core.Pipeline;

public sealed class PipelineRunner : IDisposable
{
    private readonly AppCore _core;
    private readonly PipelineOptions _options;
    private readonly GainStage _gainStage;
    private readonly BalanceStage _balanceStage;
    private readonly VolumeStage _volumeStage;
    private readonly BiquadEqualizer _equalizer;
    private readonly ChannelDelay _channelDelay;
    private readonly VuMeter _vuMeter;
    private readonly SpectrumAnalyzer _spectrumAnalyzer;
    private readonly BroadcastChannel<ReadOnlyMemory<byte>> _broadcast;

    public StreamingFormat Format { get; set; } = StreamingFormat.Aac256;
    public StreamingLatencyMode LatencyMode { get; set; } = StreamingLatencyMode.Stable;

    private StreamServer? _streamServer;
    private IAudioSource? _audioSource;
    private Resampler? _resampler;
    private IAudioEncoder? _encoder;
    private EndpointMuteGuard? _muteGuard;
    private AudioEndpointMonitor? _endpointMonitor;
    private CancellationTokenSource? _cts;
    private Task? _pumpTask;
    private Task? _clientCountTask;
    private bool _sonosInstructed;
    private long _framesEmitted;
    private int _lastSlowWriteCount;
    private DateTime _pipelineStart;
    private DateTime _lastFrameLog;
    private int _clippingHold;

    // Everything downstream of the resampler runs at Resampler.TargetRate, so
    // the governor can hold the stream to the wall clock (issue #26).
    private readonly OutputRateGovernor _governor = new(Resampler.TargetRate);
    private long _captureDroppedAtStart;
    private long _lastCaptureDroppedBuffers;
    private long _lastCaptureDroppedSampleFrames;
    private uint _lastCaptureRate;

    private readonly SpeakerNetwork _network;
    public SonosController Controller { get; }
    public bool MutePcOutput { get; set; } = true;
    public bool CaptureAllOutputs { get; set; }
    public volatile bool AnalyzeSpectrum;
    private long _lastSignalTick;
    public bool HasRecentSignal
    {
        get
        {
            var tick = Interlocked.Read(ref _lastSignalTick);
            return tick != 0 && Environment.TickCount64 - tick < 2000;
        }
    }

    public GainStage GainStage => _gainStage;
    public BalanceStage BalanceStage => _balanceStage;
    public VolumeStage VolumeStage => _volumeStage;
    public BiquadEqualizer Equalizer => _equalizer;
    public ChannelDelay ChannelDelay => _channelDelay;
    public VuMeter VuMeter => _vuMeter;
    public SpectrumAnalyzer SpectrumAnalyzer => _spectrumAnalyzer;
    public BroadcastChannel<ReadOnlyMemory<byte>> Broadcast => _broadcast;
    public MixFormat? CurrentMixFormat { get; private set; }
    public bool IsClipping { get; private set; }
    public IPAddress? CurrentLocalIp { get; private set; }
    public string? CurrentStreamUrl { get; private set; }
    public DateTime? StartedAtUtc { get; private set; }
    public DateTime? FirstChunkAtUtc { get; private set; }
    public DateTime? FirstClientAtUtc { get; private set; }
    public long FramesEmitted => Interlocked.Read(ref _framesEmitted);

    /// <summary>
    /// Bitrate the AAC encoder accepted for the current or last session, or 0
    /// for PCM. Below <see cref="Format"/>'s bitrate when this Windows build
    /// does not support the requested rate (issue #35).
    /// </summary>
    public int EncoderBitRate { get; private set; }

    public int SlowWriteCount => _streamServer?.SlowWriteCount ?? _lastSlowWriteCount;

    /// <summary>Capture buffers the source discarded because the pump lagged.</summary>
    public long CaptureDroppedBuffers => _audioSource?.DroppedBuffers ?? _lastCaptureDroppedBuffers;

    /// <summary>Milliseconds of capture lost to those discarded buffers.</summary>
    public double CaptureDroppedMs
    {
        get
        {
            long frames = (_audioSource?.DroppedSampleFrames ?? _lastCaptureDroppedSampleFrames) - _captureDroppedAtStart;
            uint rate = CurrentMixFormat?.SampleRate ?? _lastCaptureRate;
            return rate > 0 ? frames * 1000.0 / rate : 0;
        }
    }

    /// <summary>Milliseconds of silence the governor inserted to hold the output to real time.</summary>
    public double PaddedSilenceMs => _governor.PaddedMs;

    /// <summary>Milliseconds of audio the governor skipped because output ran ahead of real time.</summary>
    public double TrimmedMs => _governor.TrimmedMs;

    /// <summary>
    /// Current output debt in milliseconds: positive means the stream is behind
    /// the wall clock (Sonos will starve), negative means it is ahead.
    /// </summary>
    public double CurrentClockSkewMs => _governor.SkewMs;

    /// <summary>
    /// Raised on the pump thread when the pump loop terminates with an
    /// unhandled exception after it started. Failures while creating the
    /// resampler or encoder are thrown from <see cref="StartAsync"/> instead.
    /// </summary>
    public event EventHandler<Exception>? PumpCrashed;

    /// <summary>
    /// Raised when the default audio endpoint format changes while streaming.
    /// </summary>
    public event EventHandler? FormatChanged;

    /// <summary>
    /// Raised once when Sonos never opens the HTTP stream after playback starts.
    /// </summary>
    public event EventHandler? NoClientConnected;

    public PipelineRunner(AppCore core, PipelineOptions? options = null, SpeakerNetwork? network = null)
    {
        _core = core;
        _network = network ?? new SpeakerNetwork();
        Controller = new SonosController(_network);
        _options = options ?? new PipelineOptions();
        _gainStage = new GainStage();
        _balanceStage = new BalanceStage();
        _volumeStage = new VolumeStage();
        _equalizer = new BiquadEqualizer();
        _channelDelay = new ChannelDelay();
        _vuMeter = new VuMeter();
        _spectrumAnalyzer = new SpectrumAnalyzer();
        _broadcast = new BroadcastChannel<ReadOnlyMemory<byte>>(_options.BroadcastCapacity);
    }

    public async Task StartAsync(SonosDevice device, CancellationToken ct)
    {
        _sonosInstructed = false;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _cts.Token;

        var selection = _core.Selection;
        var captureTarget = ProcessCaptureTarget.Resolve(selection, CaptureAllOutputs);

        Interlocked.Exchange(ref _lastSignalTick, 0);
        _spectrumAnalyzer.Reset();
        var localIp = _network.StreamAddress(device.Ip);
        CurrentLocalIp = localIp;
        _streamServer = new StreamServer(_broadcast, _options.HttpPort, Format, localIp);
        _streamServer.Start();
        Log.Information("Pipeline latency mode: {LatencyMode}, captureBuffer={CaptureBufferMs} ms, pcmFlushBytes={PcmFlushBytes}",
            LatencyMode, LatencyMode.CaptureBufferMs(), LatencyMode.PcmFlushBytes());

        if (captureTarget is { } target)
        {
            Log.Information("Starting process loopback for pid={Pid} mode={Mode} on OS build {Build}",
                target.Pid, target.Mode, Environment.OSVersion.Version.Build);
            if (!ProcessLoopbackSource.IsSupported(out var reason))
                throw new InvalidOperationException(reason);

            try
            {
                var plb = new ProcessLoopbackSource(target.Pid, target.Mode, LatencyMode.CaptureBufferMs());
                _audioSource = plb;
                plb.Start();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(target.Mode == ProcessLoopbackMode.ExcludeProcessTree
                    ? "Could not capture all outputs. Turn off compatibility mode and try again."
                    : $"Could not capture audio from \"{selection.ProcessSelection?.Name}\". The app may be silent or protected.", ex);
            }
        }
        else
        {
            _audioSource = await AudioDeviceFailure.OpenAsync(() =>
            {
                var source = new WasapiLoopbackSource(LatencyMode.CaptureBufferMs());
                try { source.Start(); return source; }
                catch { source.Dispose(); throw; }
            }, token).ConfigureAwait(false);
        }

        var mix = _audioSource.MixFormat;
        CurrentMixFormat = mix;
        Log.Information("Capture format: {Rate} Hz, {Ch} ch, {Bits}-bit, float={IsFloat}",
            mix.SampleRate, mix.Channels, mix.BitsPerSample, mix.IsFloat);

        // Media Foundation COM objects are constructed inside the pump task
        // below so creation, use, and release all happen on the same MTA
        // thread. StartAsync is typically invoked on the UI STA thread.

        _framesEmitted = 0;
        _lastSlowWriteCount = 0;
        _governor.Reset();
        _captureDroppedAtStart = 0;
        _pipelineStart = DateTime.UtcNow;
        StartedAtUtc = _pipelineStart;
        FirstChunkAtUtc = null;
        FirstClientAtUtc = null;
        _lastFrameLog = _pipelineStart;
        EncoderBitRate = 0;
        var pumpReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pumpTask = Task.Run(() => PumpLoopAsync(pumpReady, token), token);

        // Wait until the pump has built its resampler and encoder before
        // muting the PC or telling Sonos to play. They have to be created on
        // the pump thread, but a failure there (Windows 10 rejects AAC 256
        // kbps, N editions have no Media Foundation) must reach the caller as
        // a start error, not as a crash event racing the rest of this method
        // (issue #35).
        await pumpReady.Task.WaitAsync(token).ConfigureAwait(false);

        _clientCountTask = Task.Run(async () =>
        {
            var noClientWarningAt = _pipelineStart.AddSeconds(10);
            var noClientWarningRaised = false;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                    ClientCount = _broadcast.SubscriberCount;
                    if (ClientCount > 0 && FirstClientAtUtc == null)
                    {
                        FirstClientAtUtc = DateTime.UtcNow;
                        Log.Information("First Sonos client connected after {Ms:F0} ms", (FirstClientAtUtc.Value - _pipelineStart).TotalMilliseconds);
                    }

                    if (!noClientWarningRaised && FirstClientAtUtc == null && DateTime.UtcNow >= noClientWarningAt)
                    {
                        noClientWarningRaised = true;
                        Log.Warning("No Sonos client connected after {Ms:F0} ms. The speaker did not fetch {Url}; check Windows Firewall inbound access for RoomRelay, network/VLAN isolation, and that {LocalIp}:8000 is reachable from the speaker.",
                            (DateTime.UtcNow - _pipelineStart).TotalMilliseconds,
                            StreamPrivacy.Redact(CurrentStreamUrl ?? "the stream URL"),
                            CurrentLocalIp);
                        NoClientConnected?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch (OperationCanceledException) { break; }
            }
            ClientCount = 0;
        }, token);

        var endpoint = _audioSource as WasapiLoopbackSource;
        if (MutePcOutput)
        {
            try { _muteGuard = new EndpointMuteGuard(endpoint?.EndpointId); }
            catch (Exception ex) { Log.Warning(ex, "Could not mute default render endpoint"); }
        }

        if (endpoint != null)
        {
            _endpointMonitor = new AudioEndpointMonitor(endpoint.EndpointId, mix);
            _endpointMonitor.FormatChanged += (_, _) => FormatChanged?.Invoke(this, EventArgs.Empty);
        }

        var port = _streamServer.LocalEndPoint.Port;
        var streamUrl = _streamServer.StreamUrl($"{SsdpDiscovery.FormatHost(localIp)}:{port}");
        CurrentStreamUrl = streamUrl;
        Log.Information("Instructing {Name} to stream from {Url} format={Format} contentType={ContentType} radioScheme={RadioScheme}",
            device.FriendlyName, StreamPrivacy.Redact(streamUrl), Format, Format.ContentType(), !Format.IsPcm());

        _sonosInstructed = true;
        await Controller.SetUriAndPlayAsync(device, streamUrl, ct, useRadioScheme: !Format.IsPcm(), contentType: Format.MetadataMimeType(), metadataTitle: BuildMetadataTitle(selection, device)).ConfigureAwait(false);
    }

    public async Task StopAsync(SonosDevice? device)
    {
        var t0 = DateTime.UtcNow;
        _cts?.Cancel();

        // Release the local mute before any network shutdown can block or fail.
        _muteGuard?.Dispose();
        _muteGuard = null;

        // Freeze the output clock before the capture source goes away, or the
        // governor keeps counting wall-clock time against a disposed source and
        // the session's final diagnostics report many seconds of phantom debt.
        _governor.Stop();

        // Kick off the Sonos Stop SOAP in parallel with local teardown — it
        // can take seconds on a slow network and there's no reason the local
        // pipeline shutdown should wait for it. Only stop the speaker if this
        // session told it to play: a start that failed earlier must not
        // interrupt whatever the room was already playing.
        Task sonosStop = Task.CompletedTask;
        if (device != null && _sonosInstructed)
        {
            sonosStop = Task.Run(async () =>
            {
                try { await Controller.StopAsync(device).ConfigureAwait(false); }
                catch (Exception ex) { Log.Warning(ex, "Failed to stop Sonos"); }
            });
        }
        _sonosInstructed = false;

        // Stop the capture source first so the pump stops getting new frames,
        // then await the pump so the encoder/resampler aren't disposed while
        // still in use on the pump thread.
        if (_audioSource != null)
        {
            _lastCaptureDroppedBuffers = _audioSource.DroppedBuffers;
            _lastCaptureDroppedSampleFrames = _audioSource.DroppedSampleFrames;
            _lastCaptureRate = CurrentMixFormat?.SampleRate ?? 0;
        }
        _audioSource?.Dispose();

        if (_pumpTask != null)
        {
            try { await _pumpTask.ConfigureAwait(false); } catch { }
            _pumpTask = null;
        }
        _audioSource = null;
        _spectrumAnalyzer.Reset();
        // The pump owns and disposes Media Foundation objects on its own
        // thread. They should already be null after the awaited pump exit.

        if (_clientCountTask != null)
        {
            try { await _clientCountTask.ConfigureAwait(false); } catch { }
            _clientCountTask = null;
        }

        if (_streamServer != null)
        {
            _lastSlowWriteCount = _streamServer.SlowWriteCount;
            await _streamServer.ShutdownAsync().ConfigureAwait(false);
            _streamServer.Dispose();
            _streamServer = null;
        }

        _endpointMonitor?.Dispose();
        _endpointMonitor = null;

        _broadcast.CompleteAll();
        ClientCount = 0;
        CurrentMixFormat = null;
        CurrentLocalIp = null;
        CurrentStreamUrl = null;

        await sonosStop.ConfigureAwait(false);
        Log.Information("Pipeline stopped in {Ms:F0} ms", (DateTime.UtcNow - t0).TotalMilliseconds);
    }

    private async Task PumpLoopAsync(TaskCompletionSource ready, CancellationToken ct)
    {
        Log.Information("Pipeline pump loop starting");
        try
        {
            var mix = CurrentMixFormat ?? throw new InvalidOperationException("Pipeline started without a capture format.");
            if (mix.Channels > 2)
                Log.Information("Capture is {Ch}-channel; will downmix to stereo before encode", mix.Channels);
            ushort resamplerChannels = mix.Channels != 2 ? (ushort)2 : mix.Channels;
            try
            {
                _resampler = new Resampler(mix.SampleRate, resamplerChannels);
                _encoder = Format switch
                {
                    StreamingFormat.Aac128 => new MfAacEncoder(128_000),
                    StreamingFormat.Aac192 => new MfAacEncoder(192_000),
                    StreamingFormat.Aac256 => new MfAacEncoder(256_000),
                    StreamingFormat.Aac320 => new MfAacEncoder(320_000),
                    // L16Pcm is retired (issue #32) and normalized to WavPcm on
                    // load, but map it here too so a stale value can never reach
                    // the encoder switch and fall through to AAC.
                    StreamingFormat.WavPcm or StreamingFormat.L16Pcm => (IAudioEncoder)new LpcmEncoder(LatencyMode.PcmFlushBytes()),
                    _                      => new MfAacEncoder(256_000),
                };
            }
            catch (Exception ex) when (MediaFoundationAvailability.IsMissing(ex))
            {
                throw new InvalidOperationException(MediaFoundationAvailability.MissingMessage, ex);
            }

            EncoderBitRate = _encoder is MfAacEncoder aac ? aac.BitRate : 0;
            ready.TrySetResult();

            // Anchor the output clock before the first buffer arrives, so a
            // silent PC still gets a real-time stream of silence rather than an
            // empty response body.
            _governor.Start();
            _captureDroppedAtStart = _audioSource?.DroppedSampleFrames ?? 0;

            var stallTimeout = TimeSpan.FromMilliseconds(LatencyMode.StallTimeoutMs());
            Log.Information("Pump stall timeout: {Ms} ms (capture buffer {BufferMs} ms)",
                LatencyMode.StallTimeoutMs(), LatencyMode.CaptureBufferMs());

            int iter = 0;
            while (!ct.IsCancellationRequested)
            {
                iter++;
                PcmFrameF32? frame;
                var captureStalled = false;
                try
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(stallTimeout);
                    frame = await _audioSource!.NextFrameAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Capture has been idle long enough that nothing can still be
                    // in flight, which normally just means nothing is playing on
                    // the PC. Produce no frame: the rate governor fills the gap
                    // with exactly as much silence as the wall clock calls for.
                    // Fabricating a fixed 100 ms of silence per timeout instead
                    // under-delivered by the timeout overshoot (issue #26).
                    frame = null;
                    captureStalled = true;
                }
                catch (OperationCanceledException) { break; }

                if (frame == null && !captureStalled)
                {
                    Log.Warning("Pump got null frame at iter={Iter}, exiting", iter);
                    break;
                }

                if (frame != null)
                {
                    if (iter <= 3)
                        Log.Information("Pump iter {Iter}: frame {Samples} samples @ {Rate} Hz / {Ch} ch", iter, frame.Samples.Length, frame.SampleRate, frame.Channels);

                    var samples = frame.Samples.AsSpan();
                    if (AnalyzeSpectrum)
                        _spectrumAnalyzer.Process(samples, frame.Channels, frame.SampleRate);
                    foreach (var sample in samples)
                    {
                        if (MathF.Abs(sample) <= 0.0001f) continue;
                        Interlocked.Exchange(ref _lastSignalTick, Environment.TickCount64);
                        break;
                    }
                    _gainStage.Apply(samples, frame.Channels);
                    _balanceStage.Apply(samples, frame.Channels);
                    _equalizer.Process(samples, frame.Channels);
                    _channelDelay.Process(samples, frame.Channels);
                    _volumeStage.Apply(samples);
                    UpdateClipping(samples);
                    _vuMeter.Process(samples, frame.Channels);

                    var resamplerInput = frame.Channels != 2 ? PcmConvert.DownmixToStereo(frame) : frame;
                    var i16Frame = _resampler.Process(resamplerInput);
                    EncodeGoverned(i16Frame);
                }
                else
                {
                    PadToWallClock();
                }

                var chunk = _encoder.FlushChunk();
                if (!chunk.IsEmpty)
                {
                    if (FirstChunkAtUtc == null)
                    {
                        FirstChunkAtUtc = DateTime.UtcNow;
                        Log.Information("First audio chunk emitted after {Ms:F0} ms", (FirstChunkAtUtc.Value - _pipelineStart).TotalMilliseconds);
                    }
                    _broadcast.Write(chunk);
                    Interlocked.Increment(ref _framesEmitted);
                }

                var now = DateTime.UtcNow;
                if ((now - _lastFrameLog).TotalSeconds >= 3)
                {
                    Log.Information("Pipeline: emitted {Frames} encoded frames total ({Rate:F1}/s), subscribers={Subs}, droppedSubscribers={Dropped}, " +
                        "captureDrops={CaptureDrops} ({CaptureDropMs:F0} ms), padded={PadMs:F0} ms, trimmed={TrimMs:F0} ms, clockSkew={SkewMs:F0} ms",
                        _framesEmitted, _framesEmitted / Math.Max(1.0, (now - _pipelineStart).TotalSeconds),
                        _broadcast.SubscriberCount, _broadcast.DroppedSubscribers,
                        CaptureDroppedBuffers, CaptureDroppedMs, PaddedSilenceMs, TrimmedMs, CurrentClockSkewMs);
                    _lastFrameLog = now;
                }
            }

            if (_encoder != null)
            {
                try
                {
                    var drained = _encoder.Drain();
                    if (!drained.IsEmpty)
                        _broadcast.Write(drained);
                }
                catch { }
            }
            Log.Information("Pipeline pump loop exited normally ({Frames} frames emitted)", _framesEmitted);
        }
        catch (Exception ex)
        {
            if (ready.TrySetException(ex))
            {
                // StartAsync is still waiting for the encoder and throws this
                // to its caller, which reports it on the UI thread.
                Log.Error(ex, "Pipeline could not create the {Format} encoder", Format);
            }
            else
            {
                Log.Error(ex, "Pipeline pump loop crashed after {Frames} frames", _framesEmitted);
                PumpCrashed?.Invoke(this, ex);
            }
        }
        finally
        {
            // Never leave StartAsync waiting if the loop exits before the
            // encoder is ready (a no-op once it has been completed).
            ready.TrySetCanceled();
            _encoder?.Dispose();
            _encoder = null;
            _resampler?.Dispose();
            _resampler = null;
        }
    }

    public int ClientCount { get; private set; }

    private static string BuildMetadataTitle(Selection selection, SonosDevice device)
    {
        var source = selection.Source == AudioSourceSelection.Process && selection.ProcessSelection != null
            ? selection.ProcessSelection.Name
            : "Whole system";
        return $"RoomRelay - {source} to {device.FriendlyName}";
    }

    /// <summary>Encodes one resampled frame, holding the output to real time.</summary>
    private void EncodeGoverned(PcmFrameI16 i16Frame)
    {
        if (_governor.Accept(i16Frame.FrameCount))
            _encoder!.Encode(i16Frame);

        PadToWallClock();
    }

    /// <summary>Inserts silence when output has fallen behind the wall clock.</summary>
    private void PadToWallClock()
    {
        if (_encoder == null) return;

        int pad = _governor.PadFrames();
        if (pad <= 0) return;

        _encoder.Encode(new PcmFrameI16(
            new short[pad * Resampler.TargetChannels], Resampler.TargetRate, Resampler.TargetChannels));
    }

    private void UpdateClipping(ReadOnlySpan<float> samples)
    {
        var clipped = false;
        for (int i = 0; i < samples.Length; i++)
        {
            if (MathF.Abs(samples[i]) >= 0.999f)
            {
                clipped = true;
                break;
            }
        }

        if (clipped)
            _clippingHold = 30;
        else if (_clippingHold > 0)
            _clippingHold--;

        IsClipping = _clippingHold > 0;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        Controller.Dispose();
        _audioSource?.Dispose();
        // The pump owns Media Foundation objects; disposing them from here
        // can cross COM apartments and crash native MFTs.
        _streamServer?.Dispose();
        _muteGuard?.Dispose();
        _endpointMonitor?.Dispose();
        _cts?.Dispose();
    }
}
