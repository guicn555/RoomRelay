# AGENTS.md — C# / .NET 10 WinUI3 RoomRelay

Guidance for working in the C# implementation.

## What this is

Windows-only .NET 10 / WinUI 3 desktop app that:

- Captures system audio via WASAPI loopback (raw CsWin32; no NAudio).
- Resamples / converts to 48 kHz s16 stereo (pure C# pass-through when the
  device is already at 48 kHz, otherwise the Windows Media Foundation
  resampler MFT).
- Encodes to AAC-LC (256 kbps by default, stepping down where Windows does
  not support the rate, see gotcha 47) using the Windows Media Foundation AAC
  encoder MFT, configured with `MF_MT_AAC_PAYLOAD_TYPE = 1` so output is
  already ADTS-framed.
- Serves the ADTS stream on `http://<host>:8000/stream.aac` from a raw
  `TcpListener` HTTP/1.0 server.
- Discovers Sonos speakers via SSDP (concurrent per-NIC, IPv4 + IPv6), pulls
  user-set zone names from `ZoneGroupTopology`, filters to coordinators, and
  pushes the URL via UPnP SOAP `SetAVTransportURI` + `Play`.
- Optionally mutes the local render endpoint. Some drivers silence loopback too.

There is **no FFmpeg dependency** and **no NAudio dependency**. Everything
that touches audio goes through Windows Media Foundation or raw WASAPI via
CsWin32-generated bindings.

## Build & run

```powershell
dotnet build                                  # debug build (all 3 projects)
dotnet build -c Release                       # release build
dotnet build -c Release -p:Platform=ARM64     # native ARM64 build (skips Tests, see gotcha 45)
dotnet run --project src/SonosStreaming.App   # launch the app
dotnet test                                   # run unit + integration tests
```

**Prerequisites:**
- .NET 10 SDK.
- Windows App Runtime 2.0 framework package (run
  `Get-AppxPackage *WindowsAppRuntime.2.0*` to check).

The project uses **framework-dependent** deployment (`WindowsAppSDKSelfContained=false`,
`WindowsPackageType=None`) with a **custom `Program.cs`** entry point (`DISABLE_XAML_GENERATED_MAIN`).
The Windows App Runtime is resolved via `Bootstrap.Initialize(0x00020000)` at
startup — this must happen before any WinUI types are touched.

The app binds `0.0.0.0:8000` and sends SSDP multicast on first scan — a firewall
prompt is expected on first run.

## Solution layout

```
csharp/
  SonosStreaming.sln
  Directory.Build.props                  # shared: net10.0-win, x64 + ARM64, unsafe, C# preview
  src/
    SonosStreaming.Core/                  # .NET library — audio, network, state, pipeline
      NativeMethods.txt                   # CsWin32 bindings list (Core)
      Audio/
        PcmFrameTypes.cs                 # PcmFrameF32, PcmFrameI16, PcmConvert
        IAudioSource.cs                  # IAudioSource interface, MixFormat record
        WasapiCaptureBase.cs             # Template-method base for WASAPI capture sources
        WasapiLoopbackSource.cs          # Raw CsWin32 WASAPI loopback + silence injection
        ProcessLoopbackSource.cs         # ActivateAudioInterfaceAsync VAD\Process_Loopback
        SyntheticSource.cs              # Sine / silence / noise test source
        Resampler.cs                    # Pass-through @ 48 kHz, MF resampler MFT otherwise
        MfAacEncoder.cs                 # Media Foundation AAC encoder MFT (CLSID_CMSAACEncMFT)
        AacBitrateFallback.cs           # Steps down to a bitrate this Windows build's MFT accepts
        MediaFoundationAvailability.cs  # Recognises "no Media Foundation" (N/KN editions, Server)
        AdtsFrameScanner.cs             # ADTS header parse + scan utility
        EndpointMuteGuard.cs            # IAudioEndpointVolume mute guard via CsWin32
        AudioEndpointMonitor.cs         # Polls default endpoint format; raises FormatChanged
        Dsp/
          GainStage.cs                  # Per-channel gain (SIMD)
          VolumeStage.cs                # Global volume scalar with soft clip
          VuMeter.cs                    # RMS + peak per channel
          BiquadEqualizer.cs            # 3-band RBJ peaking EQ
          ChannelDelay.cs              # Per-channel ring buffer delay
          SpectrumAnalyzer.cs           # MathNet FFT, 64-band log-scale, -90..0 dB
      Network/
        BroadcastChannel.cs             # Per-subscriber Channel<T> fan-out
        StreamServer.cs                 # Raw TcpListener HTTP/1.0 server
        SsdpDiscovery.cs                # SSDP M-SEARCH (concurrent per-socket, IPv4+IPv6)
        SonosController.cs              # SOAP SetAVTransportURI / Play / Stop
        TopologyResolver.cs             # ZoneGroupState → coordinators + zone names
        LocalIpResolver.cs              # UDP-connect trick for NIC selection (dual-stack)
        ISonosController.cs             # Interface for testability
        ISsdpDiscovery.cs               # Interface for testability
        ITopologyResolver.cs            # Interface for testability
        IStreamServer.cs                # Interface for testability
      State/
        AppCore.cs                      # Idle / Starting / Streaming / Stopping state machine
        AppSettings.cs                  # JSON settings persistence (%APPDATA%\RoomRelay\settings.json)
      Pipeline/
        PipelineRunner.cs               # Orchestrates capture → DSP → encode → stream → SOAP
        PipelineOptions.cs              # Config constants
    SonosStreaming.App/                  # WinUI 3 unpackaged desktop app
      NativeMethods.txt                  # CsWin32 bindings list (App)
      app.manifest                      # PerMonitorV2 DPI awareness, asInvoker, Win10/11 compat
      Program.cs                        # Custom entry: Bootstrap + Application.Start
      App.xaml / App.xaml.cs            # DI container, Serilog, tray setup
      MainWindow.xaml.cs                # Mica backdrop, HWND caching, DPI-scaled window sizing
      Assets/sonos-streaming.ico
      Views/
        MainPage.xaml                   # Declarative UI: cards, sliders, ListView, transport
        MainPage.xaml.cs                # Code-behind: minimal, binds to MainViewModel
      ViewModels/
        MainViewModel.cs                # CommunityToolkit.Mvvm partial properties + RelayCommands
      Services/
        SharedGuiBridge.cs              # Thin polling service: pipeline → VM push (33 ms)
      Controls/
        VuMeterControl.xaml.cs          # Track + colored bar L/R (binds via DPs)
        SpectrumControl.xaml.cs         # Win2D CanvasControl, repaints @ 30 fps (binds via DPs)
      Converters/
        BoolToVisibilityConverter.cs    # x:Bind converter for button busy states
      Tray/
        TrayIconHost.cs                 # H.NotifyIcon TaskbarIcon + native Win32 PopupMenu
  tests/
    SonosStreaming.Tests/                # xUnit + FluentAssertions + FsCheck
```

## Data flow

```
WASAPI capture thread → PcmFrameF32 → DSP (gain → EQ → delay → volume → VU → spectrum)
                                                  ↓
                                             Resampler (f32 → i16 @ 48 kHz)
                                                  ↓
                                        MfAacEncoder (Windows Media Foundation)
                                                  ↓
                                    ADTS-framed AAC bytes accumulated in 16 KB batches
                                                  ↓
                                        BroadcastChannel<ReadOnlyMemory<byte>>
                                                  ↓
                                         StreamServer (TCP, HTTP/1.0)
                                        /          |          \
                                  Sonos conn   Sonos conn    ...
```

- Capture runs on a dedicated MTA thread driven off WASAPI's
  `SetEventHandle` event; it pumps `IAudioCaptureClient::GetBuffer` /
  `ReleaseBuffer` and writes `PcmFrameF32` into a `Channel`.
- A separate background thread injects silence on idle so the encoder
  keeps producing frames even when nothing is playing on the PC.
- `PipelineRunner.PumpLoopAsync` runs on `Task.Run` (thread pool MTA).
  The MF encoder is constructed **inside** the pump task because MF MFTs
  are apartment-bound to the thread that creates them; constructing on
  the UI (STA) thread and using on the pump (MTA) thread access-violates
  inside `ProcessInput`.
- `MfAacEncoder` accumulates ADTS frames into an internal 16 KB batch
  buffer. `FlushChunk()` returns the accumulated bytes, reducing `byte[]`
  allocations from ~47/sec to ~4–5/sec.
- `BroadcastChannel` fans one encoded stream out to every connected Sonos;
  lagging subscribers are dropped and must reconnect.
- A polling task reads `BroadcastChannel.SubscriberCount` every 500 ms and
  publishes it to `SharedGuiBridge`, which pushes values into
  `MainViewModel` observable properties for UI binding.

## Key decisions & gotchas

1. **WinUI 3 unpackaged bootstrap.** Call `Bootstrap.Initialize(0x00020000)`
   **before** any WinUI types are used, and create `new App()` **inside**
   the `Application.Start` callback (creating it before causes
   `RPC_E_WRONG_THREAD`). The generated `ApplicationConfiguration.Initialize()`
   is not used; `Program.cs` calls `WinRT.ComWrappersSupport.InitializeComWrappers()`
   + `new App()` explicitly.

2. **SxS / FailFast crash with self-contained mode.**
   `WindowsAppSDKSelfContained=true` bundles WinRT DLLs (including
   `CoreMessagingXP.dll`) locally. When `Bootstrap.Initialize` also
   initializes the system runtime, two copies load in the same process and
   trigger a native FailFast at `Application.Start`. Use
   `WindowsAppSDKSelfContained=false` and rely on the system-installed
   Windows App Runtime 2.0 framework package.

3. **MF AAC encoder needs payload type 1 for ADTS.** The MFT can emit raw
   AAC (no framing) or ADTS. Sonos requires ADTS over HTTP, so we set
   `MF_MT_AAC_PAYLOAD_TYPE = 1` on the output media type and skip any
   manual ADTS wrapping.

4. **MF AAC encoder timestamps are mandatory.** `IMFTransform::ProcessInput`
   returns `MF_E_NOTACCEPTING` (0xC00D36B5) without `SetSampleTime` +
   `SetSampleDuration` on every input sample. Units are 100-ns; for 48 kHz
   the duration of one 1024-sample AAC frame is `1024 * 10_000_000 / 48000`
   hns.

5. **AAC encoder needs a sample accumulator.** WASAPI buffers are typically
   smaller than the 1024-sample AAC frame (~10 ms vs 21.3 ms). Without
   accumulation each buffer either produces zero AAC frames (buffer < 1024
   samples → whole buffer discarded) or drops the tail, which sounds
   choppy. `MfAacEncoder` carries leftover samples across `Encode()` calls
   in a 1024-sample ring and emits a full frame whenever the ring fills.

6. **MF MFTs are apartment-bound.** Construct the encoder on the same
   thread that uses it. The pump task is MTA, so `_encoder = new
   MfAacEncoder()` runs at the top of `PumpLoopAsync`. Creating the
   encoder on the UI (STA) thread and calling it from the pump (MTA)
   thread access-violates the first `ProcessInput`.

7. **WASAPI float detection via `WaveFormatExtensible.SubFormat`.**
   Shared-mode loopback on most devices delivers IEEE float in a
   `WaveFormatExtensible` whose `wFormatTag` reports `WAVE_FORMAT_EXTENSIBLE`,
   not `WAVE_FORMAT_IEEE_FLOAT`. Reading only `wFormatTag` misclassifies
   float audio as int and reinterprets the bit patterns, making Sonos
   play near-silent garbage. `WasapiCaptureBase.DecodeWaveFormat`
   inspects `SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT` first.

8. **`NextFrameAsync` must propagate `OperationCanceledException`.** The
   pump wraps each `NextFrameAsync` in a 100 ms timeout CTS so it can
   inject silence when capture stalls. If the source swallows the
   `OperationCanceledException` and returns `null`, the pump interprets
   that as "source exhausted" and exits — the stream dies after a few
   iterations whenever capture races the silence-injection timer. Let
   cancellation throw up to the pump.

9. **`IAudioClient.GetService` returns a raw pointer.** Since CsWin32
   0.3.371 the generated signature is `GetService(Guid* riid, out void*
   ppv)` (the metadata has no `iid_is` on `ppv`), while
   `IMMDevice.Activate` still yields `out object`. Wrap the pointer with
   `Marshal.GetObjectForIUnknown((IntPtr)p)` and then `Marshal.Release`
   it, since the RCW holds its own reference. Older CsWin32 (0.3.275)
   emitted `out object` here, so check the generated signature after a
   CsWin32 bump: `-p:EmitCompilerGeneratedFiles=true` dumps it.

10. **The process-loopback `IAudioClient` is MTA-bound (issue #36).**
    `ActivateAudioInterfaceAsync` completes on an MTA worker thread, and
    the object it activates for `VAD\Process_Loopback` is neither agile
    (no `IAgileObject`, no free-threaded marshaler) nor marshalable: no
    proxy/stub is registered for `IAudioClient`, so
    `CoMarshalInterThreadInterfaceInStream` and `RoGetAgileReference`
    fail with `REGDB_E_IIDNOTREG`. Any call on its RCW from an STA, such
    as the WinUI thread, throws `InvalidCastException` /
    `E_NOINTERFACE`, which reads like the target app being unsupported.
    In 1.4.0 every per-application capture failed this way at
    `Initialize`, and `Shutdown` silently failed to `Stop`. So
    `ProcessLoopbackSource.Start`, `Stop` and the RCW releases go through
    `WasapiCaptureBase.RunInMta`, which hops to the thread pool when the
    caller is STA (all MTA threads share one apartment, so any MTA
    thread will do). The Global Interface Table and agile references
    can't help, since both need a proxy/stub. The endpoint client from
    `IMMDevice::Activate` aggregates the free-threaded marshaler, which
    is why `WasapiLoopbackSource` works from the UI thread.

    This gotcha used to say `iface as IAudioClient` after
    `GetActivateResult` was unreliable; that was the same apartment
    failure. Cast `iface` directly on the callback thread. Re-wrapping it
    with `GetIUnknownForObject` / `QueryInterface` /
    `GetObjectForIUnknown` returns the same RCW with its reference count
    bumped, so `Dispose` left the client alive until a GC finalized it.
    The capture client from `GetService` shares that COM identity and is
    the same RCW too; the two `ReleaseComObject` calls in `Dispose`
    balance the two mappings.

11. **SSDP receive must be per-socket and concurrent.** `UdpClient.ReceiveAsync`
    ignores `Socket.ReceiveTimeout`. A sequential
    `foreach socket { await ReceiveAsync(ct); }` blocks forever on the
    first socket that never sees an SSDP reply (virtual adapters,
    Hyper-V, VPN NICs). `SsdpDiscovery.ScanAsync` runs one receive loop
    per socket with a shared deadline CTS and `Task.WhenAll`.

12. **Sonos zone names are entity-encoded inside the SOAP envelope.**
    `GetZoneGroupState` returns the inner XML as a single text node with
    `&lt;ZoneGroupMember … ZoneName=&quot;Living Room&quot;&gt;`.
    `TopologyResolver.ExtractZoneNames` decodes the entity entities
    once before parsing, then maps `UUID → ZoneName` so the
    user-visible room name replaces the SKU-style `friendlyName` from
    the device-description XML.

13. **Chunked encoding breaks Sonos.** `StreamServer` forces HTTP/1.0
    responses (no `Transfer-Encoding: chunked`). Without this, hyper /
    Kestrel-style framing causes a 404 from Sonos.

14. **`x-rincon-mp3radio://` URI prefix.** Makes Sonos treat the URL as
    a radio stream and skip file-format probing. Without it Sonos 404s
    on AAC. **Do NOT use this prefix for LPCM/WAV** — Sonos returns
    UPnP error 714 (Illegal MIME-type). LPCM must use a plain `http://`
    URI so Sonos respects the `audio/wav` Content-Type header.

15. **Stereo pairs / zone groups.** Only the Coordinator accepts `Play`.
    `TopologyResolver` filters non-coordinators by querying
    `GetZoneGroupState` on any one device.

16. **Endpoint mute vs loopback.** Some drivers silence captured audio when
    muted (#23, #27). Honor MutePcOutput and restore only the original endpoint
    if RoomRelay muted it. Never switch from process capture to whole-system
    capture without explicit user selection.

17. **State machine mustn't tear down on double-clicks.**
    `AppCore.BeginStart` throws if already in `Streaming`.
    `MainViewModel.StartAsync` catches that and returns
    early without touching the pipeline.

18. **Tray context menu on unpackaged WinUI 3.**
    `H.NotifyIcon.TaskbarIcon.ContextFlyout` (XAML `MenuFlyout`) lacks
    a visual-tree parent for off-screen tray icons, so the flyout pops
    in the bottom-left of the screen and clicks vanish. Use the native
    `H.NotifyIcon.Core.PopupMenu` invoked from the
    `RightClickCommand` handler at the cursor position, and bypass the
    XAML flyout entirely.

19. **Quit must let the window actually close.** `MainWindow.OnClosed`
    intercepts the close with `args.Handled = true` to hide-to-tray.
    `Application.Current.Exit()` triggers a window close that this
    handler then cancels — the app stays alive. The handler now checks
    a `_exiting` flag (`MainWindow.MarkExiting()`) that the tray Quit
    handler sets before calling `Exit()`.

20. **Partial properties need `LangVersion=preview` in 8.4.0.** The MVVM
    Toolkit 8.4 source generator implements
    `[ObservableProperty] public partial T Prop { get; set; }` only when
    the C# language version is `preview`. With `LangVersion=13` the
    generator produces nothing and you get
    `CS9248: must have an implementation part`. `Directory.Build.props`
    sets `<LangVersion>preview</LangVersion>`.

21. **`.ConfigureAwait(false)` everywhere in Core.** Every `await` in
    `SonosStreaming.Core` uses `.ConfigureAwait(false)` so library code
    doesn't capture the caller's synchronization context. This prevents
    deadlocks when Core methods are called from UI-thread-bound code.

22. **Settings save is debounced.** `AppSettings.Save()` resets a 500 ms
    timer instead of writing immediately. Callers (slider change handlers)
    can invoke it freely without flooding the disk. The actual flush is
    protected by a `Lock` for thread safety.

23. **ADTS frame batching.** `MfAacEncoder` no longer returns a
    `List<ReadOnlyMemory<byte>>` per `Encode()` call. Instead it
    appends ADTS frames to an internal batch buffer and emits chunks
    via `FlushChunk()`. This amortizes allocations and reduces GC
    pressure by ~90% on the hot path.

24. **TCP tuning for real-time streaming.** `StreamServer` sets
    `TcpClient.NoDelay = true` and scales `SendBufferSize` by format:
    8 KB for AAC (~256 ms at 256 kbps), 64 KB for LPCM (~340 ms at
    1.5 Mbps). The larger buffer prevents TCP backpressure stalls at
    LPCM's higher bitrate.

25. **Pipeline crash surfacing.** `PipelineRunner` raises a
    `PumpCrashed` event when the pump loop hits an unhandled exception
    after it has started. `MainViewModel` handles it on the UI thread
    (gotcha 48), transitions the state machine to Idle, and shows an
    `InfoBar` with the exception message. A failure while the pump builds
    its resampler and encoder is not a crash event: `StartAsync` waits for
    the pump's ready signal before it mutes the endpoint or sends SOAP, and
    rethrows the failure, so `MainViewModel.StartAsync` reports it like any
    other start error and Sonos is never told to play a stream that will
    not come. `StopAsync` only sends Sonos `Stop` if the session got as far
    as sending `Play`, so a failed start leaves the room's own playback
    alone.

26. **Audio endpoint format monitor.** `AudioEndpointMonitor` polls
    `WasapiLoopbackSource.ProbeMixFormat()` every 5 seconds. If the
    default render endpoint's mix format changes while streaming,
    `PipelineRunner` raises `FormatChanged`; the VM stops the stream
    and shows an error telling the user to restart. This avoids the
    complexity of implementing `IMMNotificationClient` in managed code.

27. **IPv6 SSDP support.** `SsdpDiscovery` scans both
    `239.255.255.250` (IPv4) and `ff02::c` (IPv6 link-local multicast).
    `LocalIpResolver` creates dual-stack sockets when the target is
    IPv6. If the IPv6 scan yields no results, the IPv4 results are
    still returned defensively.

28. **LPCM: WAV header per connection.** `LpcmEncoder` emits only raw
    little-endian 16-bit PCM (no container). The 44-byte RIFF/WAVE
    header is injected by `StreamServer` into **every** new HTTP
    response body, so late-joining or reconnecting Sonos clients always
    receive a valid WAV container header with `0xFFFFFFFF` sentinel
    sizes (streaming mode). AAC has no equivalent requirement because
    ADTS frames are self-describing.

29. **LPCM: No `x-rincon-mp3radio://`; Play timeout handling.**
    `PipelineRunner` passes `useRadioScheme: false` to
    `SonosController.SetUriAndPlayAsync` for LPCM, sending the plain
    `http://` URL. The Play SOAP command is wrapped in a try-catch;
    some Sonos models take >10 s to ACK Play while they buffer the WAV
    stream. Failing to ACK Play is non-fatal — the stream is already
    flowing via SetAVTransportURI.

30. **Sonos HTTP client timeout.** `SonosController` uses a 30 s
     `HttpClient.Timeout` (was 10 s). For WAV streams Sonos may buffer
     several seconds of PCM before responding to SOAP Play, so the
     shorter timeout caused pipeline teardowns that killed working
     streams.

31. **SSDP UDN filtering.** `SsdpDiscovery` rejects devices whose UDN
    doesn't start with `uuid:RINCON_`. This prevents non-Sonos UPnP
    devices (Hue bridges, etc.) from appearing in the speaker list.
    `LookupAsync` (Add by IP) throws `InvalidOperationException` for
    non-Sonos UDNs. The `ScanAsync` path silently skips them.

32. **Per-application capture enumerates only user-facing processes.**
    `EnumerateActiveAudioProcesses` filters out the RoomRelay process
    itself, system services (`svchost`, `dllhost`, etc.), shell/terminal
    windows, browsers (available under Show all audio sessions), and anything under
    `C:\Windows`. Only processes with a visible window, a window title,
    or a known media player name are shown. Expired sessions are
    excluded; inactive sessions are included so users can
    pre-select before playback starts.

33. **Process loopback COM errors are user-friendly.** An activation
    result without `IAudioClient` (E_NOINTERFACE) and an
    `InvalidCastException` from `Initialize` are both rethrown as
    `InvalidOperationException` with guidance to switch to "Whole system"
    mode. The pipeline wraps the error again with the app name and PID.
    Since the issue #36 fix, an `E_NOINTERFACE` from `Initialize` means a
    call reached the client from an STA (gotcha 10), not that the app is
    protected.

34. **Spectrum analyzer runs before all DSP stages.** The visualizer
    reflects the input signal before gain, EQ, and volume are applied,
    so it shows a consistent view regardless of user slider positions.

35. **Sonos track title via DIDL-Lite metadata.** `BuildSetUriEnvelope`
    accepts an optional `metadataTitle`. When provided, the
    `CurrentURIMetaData` element contains a DIDL-Lite document with
    `dc:title` set to `"RoomRelay — {FriendlyName}"`, so Sonos
    displays the room name instead of a random stream filename.

36. **Speaker list is disabled during streaming.** The `ListView` is
    bound to `IsNotStreaming` so accidental re-selection mid-stream
    can't desync the UI from the core state. `OnSelectedSpeakerChanged`
    reverts the selection if `SetSpeaker` throws.

37. **MenuBar replaced with flyout button.** The top menu bar was
    replaced by a subtle overflow button with a `MenuFlyout`,
    matching the card-based UI. Commands bind directly to VM commands.

38. **The output stream must be paced against a wall clock.** Nothing
    downstream of capture paces the stream, so anything that loses
    capture buffers permanently shortens it. AAC tolerates a shortfall
    (ADTS frames are self-describing and Sonos resyncs); raw PCM does
    not, so the speaker's jitter buffer drains and playback stalls
    after a minute or so. `OutputRateGovernor` compares sample frames
    produced against what the clock says should exist, pads the
    shortfall with silence, and skips a buffer when output runs more
    than 250 ms ahead. `PipelineRunner` anchors it with `Start()` at
    the top of the pump, **not** on the first captured frame: WASAPI
    loopback delivers nothing at all while the endpoint has no active
    stream, so waiting for real audio would send a silent PC's Sonos
    an empty response body.

39. **Stream subscribers must be unsubscribed.** `BroadcastChannel`
    hands out a `Channel<T>` per HTTP connection; `StreamServer`
    releases it in a `finally`. An abandoned subscription keeps
    receiving chunks until its buffer fills, which inflates the client
    count shown in the UI and diagnostics, pins up to `capacity` chunks
    of audio per dead client (about 3 MB for PCM), and then logs a
    "slow subscriber" warning that reads like a network fault in bug
    reports.

40. **Group volume needs `GroupRenderingControl`.** `RenderingControl`
    `SetVolume` is per-player by definition, so on a zone group it only
    moves the coordinator. `GroupRenderingControl:1` at
    `/MediaRenderer/GroupRenderingControl/Control` scales every member
    and keeps their relative levels. It is **not** advertised in
    `device_description.xml` and bonded satellites reject it (a Sub
    answers HTTP 500), so `SonosController` falls back to
    `RenderingControl` and remembers which UDNs rejected it.

41. **Capture drops are counted, not silent.** The capture channel is
    `DropOldest`, which is right for live audio but used to discard
    buffers invisibly. `WasapiCaptureBase.WriteFrame` checks the queue
    depth first and counts drops, and the queue holds ~1 s
    (`DefaultCapacity`) rather than the 8 buffers (~80 ms) that made a
    hiccup lose audio. The counters surface in the log line and the
    diagnostics bundle.

42. **Sonos does not support `audio/L16`.** `StreamingFormat.L16Pcm` is
    retired (issue #32). `ConnectionManager` `GetProtocolInfo` returns
    the sink formats a player can decode, and on a One SL, a Beam and an
    Arc that list has 65 entries with no `audio/L16`; the only PCM ones
    are `audio/wav` and `audio/x-wav`. The failure was silent because
    `SetAVTransportURI` and `Play` both succeed and Sonos only rejects
    the stream when it opens it, reads one chunk, and finds no decoder.
    The enum member stays so an existing `settings.json` deserializes:
    `AppSettings.Load` migrates it to `WavPcm`, `Selectable` omits it
    from the picker, and the extension methods map it to the WAV
    behaviour so a stale value degrades to a format that works. When
    adding a format, check `GetProtocolInfo` on a real speaker first
    rather than trusting that a standard type is supported.

43. **The format picker indexes `Selectable`, not the enum.**
    `MainViewModel.SelectedFormatIndex` used to cast the index straight
    to `StreamingFormat`, which only worked while the values were
    contiguous and every one was offered. It now looks the value up in
    `_visibleFormats`, so retiring a format cannot silently shift what
    the other entries select.

44. **PerMonitorV2 makes window sizes physical pixels.** `app.manifest`
    declares `PerMonitorV2` DPI awareness; without it Windows
    bitmap-stretches the window and it is blurry on scaled displays. It
    has to come from the manifest so it applies before any window or
    native DLL is created. A custom manifest replaces the SDK's default
    one, so it restates `requestedExecutionLevel level="asInvoker"`.
    `AppWindow.Resize` and the `WM_GETMINMAXINFO` hook both take
    physical pixels, so `MainWindow` keeps its sizes in effective
    (96 DPI) pixels and scales them by `GetDpiForWindow / 96`. The hook
    reads the DPI on every message because it changes when the window
    moves to a monitor with a different scale factor.

45. **ARM64 solution configurations.** `Directory.Build.props` lists
    `x64;ARM64` and the solution has `Debug|ARM64` / `Release|ARM64`.
    The test project maps to x64 with no `Build.0` under the ARM64
    configurations, so Test Explorer on an x64 machine doesn't try to
    start an ARM64 test host. On ARM64 hardware, run the tests natively
    with `dotnet test --project tests/SonosStreaming.Tests -p:Platform=ARM64`.
    Without `-p:Platform`, MSBuild uses the first
    `SolutionConfigurationPlatforms` entry. The workflows pass
    `-p:Platform=x64` to restore, build and test, so CI doesn't depend
    on that order; any new workflow step that builds the solution
    should pass it too. Keeping x64 first is still worthwhile for a bare
    local `dotnet build` / `dotnet test`: if ARM64 ends up first (it
    sorts ahead of x64), those build ARM64, and because the test project
    is skipped there, `dotnet test` exits 0 without running a single
    test.

46. **`dotnet test` runs on Microsoft.Testing.Platform.** xunit.v3 4.x
    ships Microsoft.Testing.Platform 2.x, which refuses the VSTest
    bridge on the .NET 10 SDK ("Testing with VSTest target is no longer
    supported"). The repo-root `global.json` opts into the MTP runner;
    don't remove it. In this mode a solution or project path must be
    passed as `--solution` / `--project` (not positionally), and TRX
    output comes from xunit's own reporter, `--report-xunit-trx
    --report-xunit-trx-filename <name>`, not `--logger trx`.

47. **AAC bitrates depend on the Windows build.** The AAC encoder MFT
    documentation lists 96, 128, 160 and 192 kbps for stereo, and
    `GetOutputAvailableType` enumerates only those, even on Windows 11.
    Windows 11 (checked on build 26300) also accepts 256 and 320 kbps when
    `SetOutputType` asks for them directly (224 and 288 are rejected), and
    really encodes at those rates. Windows 10 22H2 (build 19045) rejects
    256 kbps with `MF_E_INVALIDMEDIATYPE` (0xC00D36B4), issue #35.
    `MfAacEncoder` therefore asks for the requested rate and steps down
    through `AacBitrateFallback.KnownBitRates` until the MFT accepts one;
    retrying `SetOutputType` on the same MFT after a rejection works.
    `PipelineRunner.EncoderBitRate` reports the rate in use and
    `MainViewModel` shows a warning when it is below the picked format. Do
    not switch to enumerating the advertised types: that would cap
    Windows 11 at 192 kbps.

48. **Pipeline events arrive off the UI thread.** `PumpCrashed` fires on
    the pump thread and `FormatChanged` on the endpoint monitor's timer
    thread. The x:Bind generated setters write straight to the control, so
    setting a bound view-model property from there throws
    `RPC_E_WRONG_THREAD`, and inside an `async void` handler on a
    thread-pool thread that exception terminates the process without
    reaching `Application.UnhandledException`. That is how an AAC encoder
    error closed RoomRelay with nothing on screen and nothing in the log
    (issue #35). `MainViewModel.RunOnUiThread` marshals these handlers onto
    the `DispatcherQueue` and logs whatever they throw, and `App` hooks
    `AppDomain.CurrentDomain.UnhandledException` so a background crash at
    least reaches the log and `crash.txt`. Any new pipeline event needs the
    same treatment.

## Testing pattern

I/O boundaries are behind interfaces:
- Audio: `IAudioSource` — real impls: `WasapiLoopbackSource`,
  `ProcessLoopbackSource`; fake: `SyntheticSource`
- Network: `ISonosController`, `ISsdpDiscovery`, `ITopologyResolver`,
  `IStreamServer` — real impls are concrete classes registered in DI;
  fakes can be injected for unit tests

Unit tests use xUnit + FluentAssertions + FsCheck. The e2e test
(`MockSonosE2E.cs`) spins up a mock Sonos HTTP+SOAP server on
`127.0.0.1:0`.

## Known gaps (what still needs work)

### Medium priority
- **Fault-injection tests for network layer.** Now that
  `ISsdpDiscovery`, `ITopologyResolver`, and `ISonosController`
  exist, we can add tests that inject timeouts, empty scan results,
  and SOAP 500 responses without spinning up real HTTP servers.

- **Re-test per-application capture of browsers.** Gotcha 32 hides
  browsers because they "fail loopback", but that conclusion predates
  the issue #36 fix, when every per-application capture failed with
  `E_NOINTERFACE`. Check Chromium and Firefox (whose audio runs in a
  child process, so the include-tree mode matters) before relaxing the
  filter.

### Low priority
- **Serilog log path discoverability.** The log lives at
  `%APPDATA%\RoomRelay\app{yyyymmdd}.log` but isn't shown in the
  UI; an "Open log" menu item would help debugging.

## Package versions

| Package                                 | Version          |
|-----------------------------------------|------------------|
| Microsoft.WindowsAppSDK                 | 2.6.5            |
| CommunityToolkit.Mvvm                   | 8.4.2            |
| H.NotifyIcon.WinUI                      | 2.4.1            |
| Microsoft.Graphics.Win2D                | 1.4.0            |
| MathNet.Numerics                        | 5.0.0            |
| Serilog                                 | 4.4.0            |
| Serilog.Sinks.File                      | 7.0.0            |
| Microsoft.Extensions.DependencyInjection | 11.0.0          |
| Microsoft.Windows.CsWin32               | 0.3.371          |

## Coding conventions

- `Serilog` for logs; exceptions propagate naturally.
- Windows-specific code in Core is not gated behind `#if WINDOWS` — the
  whole project targets `net10.0-windows10.0.26100.0` with
  `SupportedOSPlatformVersion=10.0.19041.0`.
- `unsafe` blocks are allowed (`AllowUnsafeBlocks=true`) for COM and
  Media Foundation interop. Prefer marking individual methods `unsafe`
  rather than the whole class so `await` can still be used elsewhere
  in the file.
- `ReadOnlyMemory<byte>` flows through the encode → broadcast path
  (avoids byte-array copies on the hot path).
- Pages use XAML with `x:Bind` to ViewModels for compile-time binding
  validation and hot reload support. Only custom controls built from
  primitives use imperative C#.
- `.ConfigureAwait(false)` on every `await` in `SonosStreaming.Core`.
- Prefer `Lock` over `object` for mutual exclusion (C# 14 `lock` statement
  works with both).
