using System.Collections.ObjectModel;
using System.Net;
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using SonosStreaming.App.Services;
using SonosStreaming.Core.Audio;
using SonosStreaming.Core.Network;
using SonosStreaming.Core.Pipeline;
using SonosStreaming.Core.State;
using Serilog;

namespace SonosStreaming.App.ViewModels;

public sealed record TrayRoute(SonosDevice? Room, bool PerApp, AudioProcess? Process, bool AllOutputs);

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppCore _core;
    private readonly DiagnosticsPackageService _diagnostics;
    public PipelineRunner Pipeline { get; }
    public AppSettings Settings { get; }

    public ObservableCollection<SonosDevice> Speakers { get; } = new();
    public ObservableCollection<ManualSpeakerEndpoint> SavedManualSpeakerEndpoints { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRoom))]
    public partial SonosDevice? SelectedSpeaker { get; set; }

    public ObservableCollection<AudioProcess> AudioProcesses { get; } = new();

    public AudioProcessEnumerationResult? LastAudioProcessEnumeration { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlaybackStatus), nameof(PlaybackCommand), nameof(PlaybackAction), nameof(PlaybackGlyph))]
    [NotifyPropertyChangedFor(nameof(IsConnected))]
    public partial string StateLabel { get; set; }

    [ObservableProperty]
    public partial string InputFormatLabel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlaybackStatus), nameof(IsConnected))]
    public partial int ClientCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClientStatusLabel), nameof(PlaybackStatus))]
    public partial bool InputSilent { get; set; }

    [ObservableProperty]
    public partial bool MutePcOutput { get; set; }

    // Require a fresh opt-in on each launch because this includes other outputs.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceStatusLabel), nameof(RouteLabel))]
    public partial bool CaptureAllOutputs { get; set; }

    partial void OnMutePcOutputChanged(bool value)
    {
        Settings.MutePcOutput = value;
        Settings.Save();
    }

    public bool SpectrumInView { get; set; }
    public volatile bool WindowVisible;

    public string ClientStatusLabel => StateLabel == "Streaming"
        ? ClientCount switch
        {
            0 => "Waiting for speaker...",
            _ when InputSilent => MutePcOutput ? "No input · Try turning off Mute PC output" : "Connected · No input audio",
            1 => "1 Sonos client connected",
            _ => $"{ClientCount} Sonos clients connected",
        } + (SelectedSpeaker != null ? $" ({SelectedSpeaker.Ip})" : "")
        : "No Sonos client connected";

    [ObservableProperty]
    public partial float VuL { get; set; }

    [ObservableProperty]
    public partial float VuR { get; set; }

    [ObservableProperty]
    public partial float[] Spectrum { get; set; }

    [ObservableProperty]
    public partial bool IsClipping { get; set; }

    public string ClippingStatusLabel => IsClipping
        ? "Clipping detected. Lower the stream gain or source volume."
        : "";

    [ObservableProperty]
    public partial float Volume { get; set; }

    [ObservableProperty]
    public partial float Balance { get; set; }

    [ObservableProperty]
    public partial float GainL { get; set; }

    [ObservableProperty]
    public partial float GainR { get; set; }

    [ObservableProperty]
    public partial bool GainLinked { get; set; }

    [ObservableProperty]
    public partial float EqLowDb { get; set; }

    [ObservableProperty]
    public partial float EqMidDb { get; set; }

    [ObservableProperty]
    public partial float EqHighDb { get; set; }

    [ObservableProperty]
    public partial float DelayMsL { get; set; }

    [ObservableProperty]
    public partial float DelayMsR { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RouteLabel), nameof(PlaybackStatus))]
    public partial AudioProcess? SelectedProcess { get; set; }

    [ObservableProperty]
    public partial bool ShowAllAudioSessions { get; set; }

    [ObservableProperty]
    public partial string AudioProcessStatus { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RouteLabel), nameof(PlaybackStatus))]
    public partial bool IsProcessSourceSelected { get; set; }

    [ObservableProperty]
    public partial bool IsErrorVisible { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string NotificationTitle { get; set; }

    [ObservableProperty]
    public partial Microsoft.UI.Xaml.Controls.InfoBarSeverity NotificationSeverity { get; set; }

    [ObservableProperty]
    public partial StreamingFormat SelectedFormat { get; set; }

    [ObservableProperty]
    public partial StreamingLatencyMode SelectedLatencyMode { get; set; }

    [ObservableProperty]
    public partial string EncoderLabel { get; set; }

    [ObservableProperty]
    public partial string ManualSpeakerIp { get; set; }

    [ObservableProperty]
    public partial string ManualSpeakerPort { get; set; }

    [ObservableProperty]
    public partial string ManualSpeakerStatus { get; set; }

    [ObservableProperty]
    public partial ManualSpeakerEndpoint? SelectedManualSpeakerEndpoint { get; set; }

    [ObservableProperty]
    public partial string DiscoveryStatus { get; set; }

    [ObservableProperty]
    public partial string DiagnosticsStatus { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoomVolumeLabel))]
    public partial double SonosVolume { get; set; }

    [ObservableProperty]
    public partial string SonosVolumeStatus { get; set; }

    [ObservableProperty]
    public partial ThemePreference ThemePreference { get; set; }

    public event EventHandler? ThemePreferenceChanged;

    public string SourceStatusLabel
    {
        get
        {
            if (IsProcessSourceSelected && SelectedProcess == null)
                return "Start audio in the app, then select it here.";
            if (IsProcessSourceSelected)
                return "Only the selected application is shared.";
            return CaptureAllOutputs
                ? "Shares every output, including calls and notifications."
                : "Shares the default output, including calls and notifications.";
        }
    }

    public bool IsWholeSystemSourceSelected => !IsProcessSourceSelected;

    public string AppVersionLabel => $"RoomRelay {DiagnosticsPackageService.VersionLabel.Split('+')[0]}";

    public string SelectedSpeakerLabel => SelectedSpeaker?.FriendlyName ?? "No room selected";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RouteLabel))]
    public partial string PlaybackTargetLabel { get; set; }

    public bool HasRoom => SelectedSpeaker != null;
    public TrayRoute CurrentRoute => new(SelectedSpeaker, IsProcessSourceSelected,
        IsProcessSourceSelected ? SelectedProcess : null, !IsProcessSourceSelected && CaptureAllOutputs);
    public bool IsConnected => StateLabel == "Streaming" && ClientCount > 0;
    public string RoomVolumeLabel => HasRoom && VolumeKnown ? $"{SonosVolume:0}%" : "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoomVolumeLabel))]
    public partial bool VolumeKnown { get; set; }

    public string RouteLabel
    {
        get
        {
            var source = IsProcessSourceSelected
                ? SelectedProcess?.DisplayName ?? "Per application"
                : CaptureAllOutputs ? "All PC outputs" : "Whole system";
            return $"{source}  →  {PlaybackTargetLabel}";
        }
    }

    public string PlaybackStatus => StateLabel switch
    {
        "Idle" when UpdatingRooms => "Updating rooms…",
        "Idle" when !HasRoom => "Select a room",
        "Idle" when IsProcessSourceSelected && SelectedProcess == null => "Select an application",
        "Idle" => "Ready to stream",
        "Starting…" => "Connecting…",
        "Streaming" when ClientCount == 0 => "Waiting for speaker…",
        "Streaming" when InputSilent => "Connected · No input audio",
        _ => StateLabel,
    };

    public IAsyncRelayCommand PlaybackCommand => IsNotStreaming ? StartCommand : StopCommand;
    public string PlaybackAction => StateLabel switch
    {
        "Idle" => "Start streaming",
        "Starting…" => "Cancel",
        "Stopping…" => "Stopping…",
        _ => "Stop streaming",
    };
    public string PlaybackGlyph => IsNotStreaming ? "\uE768" : StateLabel == "Starting…" ? "\uE711" : "\uE71A";

    // Not Enum.GetValues: retired formats stay in the enum so old settings
    // deserialize, but must not be offered (issue #32).
    private static readonly StreamingFormat[] _visibleFormats = StreamingFormatExtensions.Selectable.ToArray();
    public StreamingFormat[] AvailableFormats { get; } = _visibleFormats;
    public string[] AvailableFormatNames { get; } = _visibleFormats.Select(f => f.DisplayName()).ToArray();
    private static readonly StreamingLatencyMode[] _visibleLatencyModes = Enum.GetValues<StreamingLatencyMode>();
    public string[] AvailableLatencyModeNames { get; } = _visibleLatencyModes.Select(m => m.DisplayName()).ToArray();

    // Index into AvailableFormats rather than casting the enum, so the picker
    // stays correct as values are retired from the list.
    public int SelectedFormatIndex
    {
        get
        {
            var idx = Array.IndexOf(_visibleFormats, SelectedFormat.Normalize());
            return idx >= 0 ? idx : Array.IndexOf(_visibleFormats, StreamingFormat.Aac256);
        }
        set { if (value >= 0 && value < _visibleFormats.Length) SelectedFormat = _visibleFormats[value]; }
    }

    public int SelectedLatencyModeIndex
    {
        get => (int)SelectedLatencyMode;
        set { if (value >= 0) SelectedLatencyMode = (StreamingLatencyMode)value; }
    }

    public string LatencyModeHelp => SelectedLatencyMode == StreamingLatencyMode.LowLatency
        ? "Low latency uses smaller buffers for WAV PCM and may be more sensitive to Wi-Fi or older Sonos hardware."
        : SelectedFormat.IsPcm()
            ? "Stable keeps larger buffers and is recommended for music, podcasts, radio, and unreliable Wi-Fi."
            : "AAC always uses Stable mode because Sonos and AAC buffering dominate latency. Use WAV PCM for low-latency mode.";
    public string LatencyModeLabel => SelectedLatencyMode.DisplayName();
    public bool CanSelectLatencyMode => SelectedFormat.IsPcm() && IsNotStreaming;

    public bool IsNotStreaming => StateLabel == "Idle";

    private readonly ISsdpDiscovery _discovery;
    private readonly ITopologyResolver _topology;
    private DispatcherQueue? _dq;
    private Exception? _pumpCrashDuringStart;
    private Task? _processPollTask;
    private CancellationTokenSource? _processPollCts;
    private CancellationTokenSource? _sonosVolumeDebounceCts;
    private Task _pendingVolumeWrite = Task.CompletedTask;
    private bool _allowSonosVolumeApply;
    private bool _updatingSonosVolumeFromDevice;
    private long _sonosVolumeUserVersion;

    public MainViewModel(AppCore core, PipelineRunner pipeline, AppSettings settings, ISsdpDiscovery discovery, ITopologyResolver topology, DiagnosticsPackageService diagnostics)
    {
        _core = core;
        _diagnostics = diagnostics;
        // Constructed on the UI thread (OnLaunched), so this is the queue that
        // pipeline events are marshalled onto. StartAudioProcessPolling sets it
        // again from the same thread.
        _dq = DispatcherQueue.GetForCurrentThread();
        Pipeline = pipeline;
        Settings = settings;
        MutePcOutput = settings.MutePcOutput;
        _discovery = discovery;
        _topology = topology;
        StateLabel = "Idle";
        InputFormatLabel = "—";
        Spectrum = new float[64];
        Volume = settings.Volume;
        Balance = settings.Balance;
        GainL = settings.GainL;
        GainR = settings.GainR;
        GainLinked = true;
        EqLowDb = settings.EqLowDb;
        EqMidDb = settings.EqMidDb;
        EqHighDb = settings.EqHighDb;
        DelayMsL = settings.DelayMsL;
        DelayMsR = settings.DelayMsR;
        AudioProcessStatus = "Looking for app audio sessions...";
        ErrorMessage = "";
        NotificationTitle = "";
        NotificationSeverity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error;
        SelectedFormat = settings.StreamingFormat;
        SelectedLatencyMode = settings.LatencyMode;
        EncoderLabel = settings.StreamingFormat.DisplayName();
        ManualSpeakerIp = "";
        ManualSpeakerPort = "1400";
        ManualSpeakerStatus = "";
        DiscoveryStatus = "";
        DiagnosticsStatus = "";
        SonosVolume = 0;
        SonosVolumeStatus = "Select a room to read or set Sonos volume.";
        PlaybackTargetLabel = "No room selected";
        ThemePreference = settings.ThemePreference;
        Pipeline.Format = settings.StreamingFormat;
        Pipeline.LatencyMode = settings.LatencyMode;
        SyncSavedManualEndpoints();

        // Apply persisted settings to pipeline stages so restart restores the
        // user's last tuning without them having to touch any sliders.
        Pipeline.GainStage.GainL = settings.GainL;
        Pipeline.GainStage.GainR = settings.GainR;
        Pipeline.BalanceStage.Balance = settings.Balance;
        Pipeline.VolumeStage.Volume = settings.Volume;
        Pipeline.Equalizer.LowGainDb = settings.EqLowDb;
        Pipeline.Equalizer.MidGainDb = settings.EqMidDb;
        Pipeline.Equalizer.HighGainDb = settings.EqHighDb;
        Pipeline.ChannelDelay.DelayMsL = settings.DelayMsL;
        Pipeline.ChannelDelay.DelayMsR = settings.DelayMsR;

        Pipeline.PumpCrashed += OnPumpCrashed;
        Pipeline.FormatChanged += OnFormatChanged;
        Pipeline.NoClientConnected += OnNoClientConnected;
        _allowSonosVolumeApply = true;

        // A pending scan or manual lookup can replace the selected room. Keep
        // the destination stable between pressing Start and connecting.
        foreach (var command in new IAsyncRelayCommand[] { RescanCommand, AddManualSpeakerCommand, RemoveManualSpeakerCommand })
        {
            command.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(IAsyncRelayCommand.IsRunning)) return;
                StartCommand.NotifyCanExecuteChanged();
                RescanCommand.NotifyCanExecuteChanged();
                AddManualSpeakerCommand.NotifyCanExecuteChanged();
                RemoveManualSpeakerCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanEditRooms));
                OnPropertyChanged(nameof(PlaybackStatus));
            };
        }
    }

    // Raised on the endpoint monitor's timer thread; see RunOnUiThread.
    private void OnFormatChanged(object? sender, EventArgs e) =>
        OnPumpCrashed(sender, new InvalidOperationException("Windows output or audio format changed. Check the selected output and press Start again."));

    partial void OnClientCountChanged(int value)
    {
        OnPropertyChanged(nameof(ClientStatusLabel));
    }

    private void OnNoClientConnected(object? sender, EventArgs e)
    {
        var streamUrl = StreamPrivacy.Redact(Pipeline.CurrentStreamUrl ?? "the RoomRelay stream URL");
        var message = $"The selected Sonos room has not connected to {streamUrl}. Allow RoomRelay through Windows Firewall for private networks, then check that the PC and speaker are on the same reachable LAN/VLAN.";
        Log.Warning("No Sonos client connected warning shown: {Message}", message);

        if (_dq != null)
            _dq.TryEnqueue(() => ShowNotification("Speaker Not Connected", message, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning));
        else
            ShowNotification("Speaker Not Connected", message, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
    }

    // Pipeline events arrive on background threads. The handlers set
    // x:Bind-bound properties, whose generated setters throw RPC_E_WRONG_THREAD
    // off the UI thread, and an exception escaping an async void handler on a
    // thread-pool thread terminates the process without reaching
    // Application.UnhandledException. That is how an AAC encoder error used to
    // close RoomRelay with nothing on screen (issue #35).
    private void RunOnUiThread(Func<Task> handler)
    {
        async void Run()
        {
            try { await handler(); }
            catch (Exception ex) { Log.Error(ex, "Pipeline event handler failed"); }
        }

        var dq = _dq;
        if (dq == null || dq.HasThreadAccess)
            Run();
        else if (!dq.TryEnqueue(Run))
            Log.Warning("Could not queue a pipeline event onto the UI thread");
    }

    // Starts the pipeline, then rethrows a pump crash that arrived while
    // StartAsync was still awaiting Sonos, so the caller's error path handles
    // it instead of HandlePumpCrashAsync racing the start.
    private async Task StartPipelineAsync(SonosDevice speaker, CancellationToken cancellationToken)
    {
        _pumpCrashDuringStart = null;
        Pipeline.MutePcOutput = MutePcOutput;
        Pipeline.CaptureAllOutputs = !IsProcessSourceSelected && CaptureAllOutputs;
        await Pipeline.StartAsync(speaker, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_pumpCrashDuringStart is { } crash)
        {
            _pumpCrashDuringStart = null;
            ExceptionDispatchInfo.Throw(crash);
        }
    }

    // The Windows AAC encoder's bitrates depend on the Windows build (Windows
    // 10 tops out at 192 kbps), and MfAacEncoder steps down rather than fail.
    private void ShowEncoderFallbackNotice()
    {
        var format = Pipeline.Format;
        var actual = Pipeline.EncoderBitRate;
        if (format.IsPcm() || actual <= 0 || actual >= format.Bitrate())
            return;

        ShowNotification(
            "Lower AAC Bitrate",
            $"This version of Windows cannot encode {format.DisplayName()}, so RoomRelay is streaming AAC at {actual / 1000} kbps. " +
            $"Choose AAC {actual / 1000} kbps to stop seeing this message.",
            Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
    }

    partial void OnIsClippingChanged(bool value)
    {
        OnPropertyChanged(nameof(ClippingStatusLabel));
    }

    partial void OnVolumeChanged(float value)
    {
        Pipeline.VolumeStage.Volume = value;
        Settings.Volume = value;
        Settings.Save();
    }

    partial void OnBalanceChanged(float value)
    {
        Pipeline.BalanceStage.Balance = value;
        Settings.Balance = value;
        Settings.Save();
    }

    partial void OnGainLChanged(float value)
    {
        Pipeline.GainStage.GainL = value;
        Settings.GainL = value;
        Settings.Save();
        if (GainLinked && Math.Abs(GainR - value) > 0.001f)
            GainR = value;
    }

    partial void OnGainRChanged(float value)
    {
        Pipeline.GainStage.GainR = value;
        Settings.GainR = value;
        Settings.Save();
        if (GainLinked && Math.Abs(GainL - value) > 0.001f)
            GainL = value;
    }

    partial void OnEqLowDbChanged(float value)
    {
        Pipeline.Equalizer.LowGainDb = value;
        Settings.EqLowDb = value;
        Settings.Save();
    }

    partial void OnEqMidDbChanged(float value)
    {
        Pipeline.Equalizer.MidGainDb = value;
        Settings.EqMidDb = value;
        Settings.Save();
    }

    partial void OnEqHighDbChanged(float value)
    {
        Pipeline.Equalizer.HighGainDb = value;
        Settings.EqHighDb = value;
        Settings.Save();
    }

    partial void OnDelayMsLChanged(float value)
    {
        Pipeline.ChannelDelay.DelayMsL = value;
        Settings.DelayMsL = value;
        Settings.Save();
    }

    partial void OnDelayMsRChanged(float value)
    {
        Pipeline.ChannelDelay.DelayMsR = value;
        Settings.DelayMsR = value;
        Settings.Save();
    }

    partial void OnSelectedFormatChanged(StreamingFormat value)
    {
        if (!value.IsPcm() && SelectedLatencyMode != StreamingLatencyMode.Stable)
            SelectedLatencyMode = StreamingLatencyMode.Stable;

        Pipeline.Format = value;
        Settings.StreamingFormat = value;
        RememberSelectedProcessPreference();
        Settings.Save();
        EncoderLabel = value.DisplayName();
        OnPropertyChanged(nameof(SelectedFormatIndex));
        OnPropertyChanged(nameof(CanSelectLatencyMode));
        OnPropertyChanged(nameof(LatencyModeHelp));
    }

    partial void OnSelectedLatencyModeChanged(StreamingLatencyMode value)
    {
        Pipeline.LatencyMode = value;
        Settings.LatencyMode = value;
        RememberSelectedProcessPreference();
        Settings.Save();
        OnPropertyChanged(nameof(SelectedLatencyModeIndex));
        OnPropertyChanged(nameof(LatencyModeHelp));
        OnPropertyChanged(nameof(LatencyModeLabel));
        OnPropertyChanged(nameof(CanSelectLatencyMode));
    }

    partial void OnThemePreferenceChanged(ThemePreference value)
    {
        Settings.ThemePreference = value;
        Settings.Save();
        ThemePreferenceChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnManualSpeakerIpChanged(string value)
    {
        ManualSpeakerStatus = "";
        AddManualSpeakerCommand.NotifyCanExecuteChanged();
    }

    partial void OnManualSpeakerPortChanged(string value)
    {
        ManualSpeakerStatus = "";
        AddManualSpeakerCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedManualSpeakerEndpointChanged(ManualSpeakerEndpoint? value)
    {
        RemoveManualSpeakerCommand.NotifyCanExecuteChanged();
    }

    partial void OnSonosVolumeChanged(double value)
    {
        if (!_allowSonosVolumeApply || _updatingSonosVolumeFromDevice)
            return;

        var speaker = SelectedSpeaker;
        if (speaker == null)
            return;

        _sonosVolumeDebounceCts?.Cancel();
        _sonosVolumeDebounceCts?.Dispose();
        _sonosVolumeDebounceCts = new CancellationTokenSource();
        var token = _sonosVolumeDebounceCts.Token;
        var volume = (int)Math.Round(Math.Clamp(value, 0, 100));
        var version = Interlocked.Increment(ref _sonosVolumeUserVersion);
        VolumeKnown = true;
        SonosVolumeStatus = "Setting volume…";

        _pendingVolumeWrite = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token).ConfigureAwait(false);
                await Pipeline.Controller.SetVolumeAsync(speaker, volume, token).ConfigureAwait(false);
                SetSonosVolumeStatus(version, "");
                Log.Information("Set Sonos volume for {Speaker} to {Volume}", speaker.FriendlyName, volume);
            }
            // Superseded by a newer value. An HTTP timeout is also an
            // OperationCanceledException, but has to be reported as a failure.
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to set Sonos volume");
                SetSonosVolumeStatus(version, "Could not set volume. Refresh to retry.");
            }
        }, CancellationToken.None);
    }

    private void SetSonosVolumeStatus(long version, string status)
    {
        void Apply()
        {
            if (version != Interlocked.Read(ref _sonosVolumeUserVersion)) return;
            SonosVolumeStatus = status;
            VolumeKnown = status.Length == 0;
        }
        if (_dq != null)
            _dq.TryEnqueue(Apply);
        else
            Apply();
    }

    partial void OnSelectedProcessChanged(AudioProcess? value)
    {
        StartCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SourceStatusLabel));
        if (value != null && IsProcessSourceSelected && IsNotStreaming)
        {
            Settings.LastProcessName = value.Name;
            ApplyProcessPreference(value.Name);
            Settings.Save();
            try { _core.SetSource(AudioSourceSelection.Process, new AudioSourceProcessSelection { Pid = value.Pid, Name = value.DisplayName }); }
            catch (Exception ex) { Log.Warning(ex, "Cannot select process"); }
        }
    }

    // Raised on the pump thread; see RunOnUiThread.
    private void OnPumpCrashed(object? sender, Exception ex) => RunOnUiThread(() => HandlePumpCrashAsync(ex));

    private async Task HandlePumpCrashAsync(Exception ex)
    {
        if (_core.State == AppState.Starting)
        {
            // StartPipelineAsync is still awaiting the pipeline and reports
            // this itself; stopping here would tear the pipeline down under it.
            _pumpCrashDuringStart = ex;
            return;
        }
        if (_core.State != AppState.Streaming)
            return; // Already stopping or stopped.

        Log.Error(ex, "Pipeline crashed; stopping");
        await StopAsync();
        ErrorMessage = ex.Message;
        ShowNotification("Stream Error", ErrorMessage, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        StateLabel = "Idle";
    }

    partial void OnIsProcessSourceSelectedChanged(bool value)
    {
        StartCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SourceStatusLabel));
        OnPropertyChanged(nameof(IsWholeSystemSourceSelected));
    }

    partial void OnShowAllAudioSessionsChanged(bool value)
    {
        AudioProcessStatus = value
            ? "Showing all non-system audio sessions. Some entries may not support per-app capture."
            : "Showing likely user-facing audio apps only.";
        _ = RefreshAudioProcessesAsync();
    }

    // Starts a background task that refreshes the AudioProcesses collection
    // every 2s so apps opening/closing their audio sessions appear in the
    // combo without requiring a manual Rescan. Must be called from the UI
    // thread so it can capture the DispatcherQueue.
    public void StartAudioProcessPolling()
    {
        if (_processPollTask != null) return;
        _dq = DispatcherQueue.GetForCurrentThread();
        _processPollCts = new CancellationTokenSource();
        var ct = _processPollCts.Token;
        _processPollTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (WindowVisible && IsProcessSourceSelected && IsNotStreaming)
                    {
                        var enumeration = ProcessLoopbackSource.EnumerateActiveAudioProcessesWithDiagnostics(ShowAllAudioSessions);
                        _dq?.TryEnqueue(() =>
                        {
                            if (IsProcessSourceSelected && IsNotStreaming) SyncAudioProcessEnumeration(enumeration);
                        });
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Background audio process poll failed");
                }
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
            }
        }, ct);
    }

    private void SyncAudioProcessEnumeration(AudioProcessEnumerationResult enumeration)
    {
        LastAudioProcessEnumeration = enumeration;
        SyncAudioProcesses(enumeration.Processes);
        UpdateAudioProcessStatus(enumeration);
    }

    // Diffs the incoming list against AudioProcesses and adds/removes
    // individual items, instead of clearing + re-adding, so the ComboBox
    // selection isn't reset on every tick.
    private void SyncAudioProcesses(List<AudioProcess> incoming)
    {
        var incomingByPid = incoming.ToDictionary(p => p.Pid);
        for (int i = AudioProcesses.Count - 1; i >= 0; i--)
        {
            if (!incomingByPid.ContainsKey(AudioProcesses[i].Pid))
                AudioProcesses.RemoveAt(i);
        }
        var existing = AudioProcesses.Select(p => p.Pid).ToHashSet();
        foreach (var p in incoming)
        {
            if (!existing.Contains(p.Pid))
                AudioProcesses.Add(p);
        }

        if (IsProcessSourceSelected && SelectedProcess == null && !string.IsNullOrWhiteSpace(Settings.LastProcessName))
        {
            var previous = AudioProcesses.FirstOrDefault(p => string.Equals(p.Name, Settings.LastProcessName, StringComparison.OrdinalIgnoreCase));
            if (previous != null)
                SelectedProcess = previous;
        }

        StartCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SourceStatusLabel));
    }

    private void UpdateAudioProcessStatus(AudioProcessEnumerationResult enumeration)
    {
        if (!string.IsNullOrWhiteSpace(enumeration.LastError))
        {
            AudioProcessStatus = $"Could not read app audio sessions: {enumeration.LastError}";
            return;
        }

        if (enumeration.TotalSessions == 0)
        {
            AudioProcessStatus = "No Windows audio sessions found. Start playback in the app, wait a few seconds, or use Whole system.";
            return;
        }

        if (enumeration.Kept == 0 && enumeration.FilteredSkipped > 0 && !enumeration.IncludeFilteredSessions)
        {
            AudioProcessStatus = $"Found {FormatCount(enumeration.TotalSessions, "audio session")}, but none matched the app filter. Try Refresh apps or enable Show all audio sessions.";
            return;
        }

        if (enumeration.Kept == 0)
        {
            AudioProcessStatus = $"Found {FormatCount(enumeration.TotalSessions, "audio session")}, but only system, expired, or RoomRelay sessions were available.";
            return;
        }

        var mode = enumeration.IncludeFilteredSessions ? " including advanced entries" : "";
        AudioProcessStatus = $"Found {FormatCount(enumeration.Kept, "app audio session")}{mode}.";
    }

    private static string FormatCount(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    [RelayCommand]
    public async Task RefreshAudioProcessesAsync()
    {
        try
        {
            var includeFiltered = ShowAllAudioSessions;
            var enumeration = await Task.Run(() => ProcessLoopbackSource.EnumerateActiveAudioProcessesWithDiagnostics(includeFiltered));
            if (!IsNotStreaming) return;
            SyncAudioProcessEnumeration(enumeration);
            Log.Information(
                "Audio process refresh: endpoints={Endpoints}, sessions={Sessions}, system={System}, filtered={Filtered}, self={Self}, expired={Expired}, kept={Kept}, includeFiltered={IncludeFiltered}",
                enumeration.EndpointsScanned,
                enumeration.TotalSessions,
                enumeration.SystemSkipped,
                enumeration.FilteredSkipped,
                enumeration.SelfSkipped,
                enumeration.ExpiredSkipped,
                enumeration.Kept,
                enumeration.IncludeFilteredSessions);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to refresh audio processes");
            AudioProcessStatus = $"Could not refresh app audio sessions: {ex.Message}";
        }
    }

    private void ApplyProcessPreference(string processName)
    {
        var pref = Settings.ProcessPreferences.FirstOrDefault(p => string.Equals(p.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
        if (pref == null) return;

        SelectedFormat = pref.StreamingFormat;
        SelectedLatencyMode = pref.LatencyMode;
    }

    private void RememberSelectedProcessPreference()
    {
        var processName = SelectedProcess?.Name;
        if (!IsProcessSourceSelected) return;
        if (string.IsNullOrWhiteSpace(processName)) return;

        var pref = Settings.ProcessPreferences.FirstOrDefault(p => string.Equals(p.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
        if (pref == null)
        {
            pref = new AppProcessPreference { ProcessName = processName };
            Settings.ProcessPreferences.Add(pref);
        }

        pref.StreamingFormat = SelectedFormat;
        pref.LatencyMode = SelectedLatencyMode;
    }

    private bool UpdatingRooms => RescanCommand.IsRunning || AddManualSpeakerCommand.IsRunning || RemoveManualSpeakerCommand.IsRunning;
    private bool CanRescan => !UpdatingRooms;
    private List<SonosDevice>? _roomsFoundWhileStreaming;

    [RelayCommand(CanExecute = nameof(CanRescan))]
    public async Task RescanAsync()
    {
        DiscoveryStatus = "Looking for Sonos rooms…";
        var previousUdn = SelectedSpeaker?.Udn ?? _core.Selection.Speaker?.Udn ?? Settings.LastSpeakerUdn;
        List<SonosDevice> raw = new();
        string? scanProblem = null;
        try
        {
            raw = await _discovery.ScanAsync(3000);
            if (raw.Count == 0 && _discovery is SsdpDiscovery { LastLocationCount: > 0 })
                scanProblem = "Speakers responded, but RoomRelay could not read device descriptions. Check VPN routing, LocalBindAddress and TCP port 1400.";
            DiscoveryStatus = raw.Count == 0
                ? "No Sonos rooms found. Check that this PC and Sonos are on the same network, allow the firewall prompt, or add a room by IP."
                : $"Found {raw.Count} Sonos device{(raw.Count == 1 ? "" : "s")}. Resolving rooms...";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SSDP scan failed");
            scanProblem = ex is InvalidOperationException ? ex.Message : "Discovery failed. Check network access or add a room by IP.";
            DiscoveryStatus = scanProblem;
        }

        var manual = await LookupSavedManualSpeakersAsync();
        var mergedRaw = SsdpDiscovery.MergeDevices(raw, manual);
        var resolved = await ResolveWithFallbackAsync(mergedRaw);
        Log.Information("Discovery scan: raw={RawCount}, manual={ManualCount}, merged={MergedCount}, resolved={ResolvedCount}",
            raw.Count, manual.Count, mergedRaw.Count, resolved.Count);
        _core.SetDiscovered(resolved);
        Log.Information("Discovered {Count} speaker(s)", resolved.Count);
        DiscoveryStatus = resolved.Count == 0
            ? scanProblem ?? "No rooms available. Check that Sonos is powered on and reachable, then Rescan or Add by IP."
            : $"Found {resolved.Count} room{(resolved.Count == 1 ? "" : "s")}.";

        var match = string.IsNullOrEmpty(previousUdn) ? null :
            resolved.FirstOrDefault(d => string.Equals(d.Udn, previousUdn, StringComparison.OrdinalIgnoreCase));
        if (!IsNotStreaming)
        {
            // Clearing a two-way picker would drop the active selection and
            // disable the room volume control. Keep both pickers stable and
            // apply the new rooms once streaming ends.
            if (resolved.Count > 0)
                _roomsFoundWhileStreaming = resolved;
            if (match != null)
                PlaybackTargetLabel = match.FriendlyName;
            return;
        }

        _roomsFoundWhileStreaming = null;
        SyncSpeakers(resolved);
        SelectedSpeaker = match ?? (resolved.Count == 1 ? resolved[0] : null);

        try
        {
            var enumeration = ProcessLoopbackSource.EnumerateActiveAudioProcessesWithDiagnostics(ShowAllAudioSessions);
            SyncAudioProcessEnumeration(enumeration);
            Log.Information("Found {Count} active audio process(es)", enumeration.Kept);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to enumerate audio processes");
        }
    }

    public bool CanEditRooms => IsNotStreaming && !UpdatingRooms;
    public bool CanRemoveManualSpeaker => CanEditRooms && SelectedManualSpeakerEndpoint != null;

    [RelayCommand(CanExecute = nameof(CanEditRooms))]
    public async Task AddManualSpeakerAsync()
    {
        if (!TryParseManualEndpoint(ManualSpeakerIp, ManualSpeakerPort, out var ip, out var port, out var error))
        {
            ManualSpeakerStatus = error;
            return;
        }

        try
        {
            ManualSpeakerStatus = "Looking up speaker...";
            var direct = await _discovery.LookupAsync(ip, port);
            var resolved = await ResolveWithFallbackAsync([direct]);
            var merged = SsdpDiscovery.MergeDevices(Speakers, resolved);
            SyncSpeakers(merged);
            _core.SetDiscovered(merged);

            AddSavedManualEndpoint(ip, port);
            SyncSavedManualEndpoints();

            var selected = FindMatchingSpeaker(resolved.First(), merged) ?? resolved.First();
            SelectSpeaker(selected);
            DiscoveryStatus = $"Found {merged.Count} room{(merged.Count == 1 ? "" : "s")}.";

            ManualSpeakerIp = "";
            ManualSpeakerPort = "1400";
            ManualSpeakerStatus = $"Added {selected.FriendlyName}";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Manual speaker lookup failed for {Ip}:{Port}", ip, port);
            ManualSpeakerStatus = ex is InvalidOperationException && !string.IsNullOrWhiteSpace(ex.Message)
                ? ex.Message
                : $"Could not reach {ip}:{port}. Check port {port}, firewall, VPN routing and LocalBindAddress.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveManualSpeaker))]
    public async Task RemoveManualSpeakerAsync()
    {
        var endpoint = SelectedManualSpeakerEndpoint;
        if (endpoint == null) return;

        var removed = Settings.ManualSpeakerEndpoints.RemoveAll(e =>
            e.Port == endpoint.Port &&
            string.Equals(e.Ip, endpoint.Ip, StringComparison.OrdinalIgnoreCase));

        if (removed == 0)
            return;

        Settings.Save();
        ManualSpeakerStatus = $"Removed {endpoint.DisplayName}";
        SyncSavedManualEndpoints();
        await RescanAsync();
    }

    [RelayCommand]
    public void SelectSpeaker(SonosDevice device)
    {
        try
        {
            _core.SetSpeaker(device);
            SelectedSpeaker = device;
            Settings.LastSpeakerUdn = device.Udn;
            Settings.Save();
        }
        catch (Exception ex) { Log.Warning(ex, "Cannot select speaker"); }
    }

    [RelayCommand]
    public void SelectSource(AudioSourceSelection selection)
    {
        IsProcessSourceSelected = selection == AudioSourceSelection.Process;
        try
        {
            var process = selection == AudioSourceSelection.Process && SelectedProcess != null
                ? new AudioSourceProcessSelection { Pid = SelectedProcess.Pid, Name = SelectedProcess.DisplayName }
                : null;
            _core.SetSource(selection, process);
        }
        catch (Exception ex) { Log.Warning(ex, "Cannot change source"); }
    }

    [RelayCommand]
    public void UseWholeSystemSource()
    {
        IsProcessSourceSelected = false;
        SelectSource(AudioSourceSelection.WholeSystem);
    }

    [RelayCommand]
    public void SelectProcess(AudioProcess process)
    {
        try { _core.SetSource(AudioSourceSelection.Process, new AudioSourceProcessSelection { Pid = process.Pid, Name = process.DisplayName }); }
        catch (Exception ex) { Log.Warning(ex, "Cannot select process"); }
    }

    public bool CanStart => IsNotStreaming && !UpdatingRooms && HasRoom && (!IsProcessSourceSelected || SelectedProcess != null);
    public bool CanStop => StateLabel is "Streaming" or "Starting…";

    partial void OnStateLabelChanged(string value)
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        AddManualSpeakerCommand.NotifyCanExecuteChanged();
        RemoveManualSpeakerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsNotStreaming));
        OnPropertyChanged(nameof(CanSelectLatencyMode));
        OnPropertyChanged(nameof(CanEditRooms));
        OnPropertyChanged(nameof(CanRemoveManualSpeaker));
        OnPropertyChanged(nameof(ClientStatusLabel));

        if (value == "Idle" && _roomsFoundWhileStreaming is { } rooms)
        {
            _roomsFoundWhileStreaming = null;
            var udn = SelectedSpeaker?.Udn;
            SyncSpeakers(rooms);
            SelectedSpeaker = rooms.FirstOrDefault(d => string.Equals(d.Udn, udn, StringComparison.OrdinalIgnoreCase));
        }
    }

    private async Task<List<SonosDevice>> LookupSavedManualSpeakersAsync()
    {
        var devices = new List<SonosDevice>();
        foreach (var endpoint in Settings.ManualSpeakerEndpoints)
        {
            if (!IPAddress.TryParse(endpoint.Ip, out var ip))
            {
                Log.Warning("Skipping invalid saved manual speaker endpoint {Ip}:{Port}", endpoint.Ip, endpoint.Port);
                continue;
            }

            try
            {
                devices.Add(await _discovery.LookupAsync(ip, endpoint.Port));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Saved manual speaker lookup failed for {Ip}:{Port}", endpoint.Ip, endpoint.Port);
            }
        }

        return devices;
    }

    private async Task<List<SonosDevice>> ResolveWithFallbackAsync(List<SonosDevice> devices)
    {
        try
        {
            var resolved = await _topology.ResolveCoordinatorsAsync(devices);
            return resolved.Count == 0 && devices.Count > 0 ? devices : resolved;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Topology resolution failed; keeping directly discovered speaker(s)");
            return devices;
        }
    }

    private static bool TryParseManualEndpoint(
        string ipText,
        string portText,
        out IPAddress ip,
        out ushort port,
        out string error)
    {
        ip = IPAddress.None;
        port = 1400;
        error = "";

        if (!IPAddress.TryParse(ipText.Trim(), out ip!))
        {
            error = "Enter a valid IP address.";
            return false;
        }

        var trimmedPort = portText.Trim();
        if (string.IsNullOrEmpty(trimmedPort))
        {
            port = 1400;
            return true;
        }

        if (!ushort.TryParse(trimmedPort, out port) || port == 0)
        {
            error = "Enter a port from 1 to 65535.";
            return false;
        }

        return true;
    }

    private void SyncSpeakers(List<SonosDevice> devices)
    {
        Speakers.Clear();
        foreach (var d in devices) Speakers.Add(d);
    }

    private void AddSavedManualEndpoint(IPAddress ip, ushort port)
    {
        var ipText = ip.ToString();
        if (Settings.ManualSpeakerEndpoints.Any(e =>
                e.Port == port &&
                string.Equals(e.Ip, ipText, StringComparison.OrdinalIgnoreCase)))
            return;

        Settings.ManualSpeakerEndpoints.Add(new ManualSpeakerEndpoint { Ip = ipText, Port = port });
        Settings.Save();
    }

    private void SyncSavedManualEndpoints()
    {
        var previous = SelectedManualSpeakerEndpoint;
        SavedManualSpeakerEndpoints.Clear();
        foreach (var endpoint in Settings.ManualSpeakerEndpoints)
            SavedManualSpeakerEndpoints.Add(endpoint);

        SelectedManualSpeakerEndpoint = previous == null
            ? null
            : SavedManualSpeakerEndpoints.FirstOrDefault(e => e.Port == previous.Port && string.Equals(e.Ip, previous.Ip, StringComparison.OrdinalIgnoreCase));
        RemoveManualSpeakerCommand.NotifyCanExecuteChanged();
    }

    private static SonosDevice? FindMatchingSpeaker(SonosDevice device, IEnumerable<SonosDevice> candidates) =>
        candidates.FirstOrDefault(candidate =>
            string.Equals(candidate.Udn, device.Udn, StringComparison.OrdinalIgnoreCase) ||
            candidate.Ip.Equals(device.Ip) && candidate.Port == device.Port);

    partial void OnSelectedSpeakerChanged(SonosDevice? value)
    {
        _sonosVolumeDebounceCts?.Cancel();
        Interlocked.Increment(ref _sonosVolumeUserVersion);
        VolumeKnown = false;
        _updatingSonosVolumeFromDevice = true;
        try { SonosVolume = 0; }
        finally { _updatingSonosVolumeFromDevice = false; }
        StartCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedSpeakerLabel));
        OnPropertyChanged(nameof(PlaybackStatus));
        if (StateLabel != "Streaming")
            PlaybackTargetLabel = value?.FriendlyName ?? "No room selected";
        if (value != null)
        {
            try
            {
                _core.SetSpeaker(value);
                Settings.LastSpeakerUdn = value.Udn;
                Settings.Save();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Cannot select speaker; reverting");
                SelectedSpeaker = _core.Selection.Speaker;
                return;
            }
            _ = RefreshSonosVolumeAsync();
        }
        else
        {
            SonosVolumeStatus = "Select a room to read or set Sonos volume.";
        }
    }

    [RelayCommand]
    private async Task AdjustRoomVolumeAsync(int step)
    {
        if (SelectedSpeaker is not { } room) return;
        var version = Interlocked.Read(ref _sonosVolumeUserVersion);
        try
        {
            await ValidateTrayRoomAsync(room, CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            if (version != Interlocked.Read(ref _sonosVolumeUserVersion)) return;
            VolumeKnown = false;
            ShowNotification("Check room", ex.Message, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
            return;
        }
        if (version != Interlocked.Read(ref _sonosVolumeUserVersion)) return;

        // Sonos may have been adjusted from a phone while the window was hidden.
        // Refresh the group snapshot before using the same write path as the slider.
        await RefreshSonosVolumeAsync();
        if (!VolumeKnown || version != Interlocked.Read(ref _sonosVolumeUserVersion)) return;
        SonosVolume = Math.Clamp(SonosVolume + step, 0, 100);
        await _pendingVolumeWrite;
    }

    [RelayCommand]
    public async Task RefreshSonosVolumeAsync()
    {
        var speaker = SelectedSpeaker;
        if (speaker == null) return;

        var versionAtRefreshStart = Interlocked.Read(ref _sonosVolumeUserVersion);
        await _pendingVolumeWrite;
        if (versionAtRefreshStart != Interlocked.Read(ref _sonosVolumeUserVersion)) return;
        SonosVolumeStatus = "Reading volume…";
        try
        {
            var controller = Pipeline.Controller;
            // Capture each group member's current level first, so later
            // SetGroupVolume calls scale the whole group and keep the rooms'
            // relative levels intact (issue #30).
            await controller.SnapshotGroupVolumeAsync(speaker);
            var volume = await controller.GetVolumeAsync(speaker);
            if (versionAtRefreshStart != Interlocked.Read(ref _sonosVolumeUserVersion))
                return;

            _updatingSonosVolumeFromDevice = true;
            try { SonosVolume = volume; }
            finally { _updatingSonosVolumeFromDevice = false; }
            VolumeKnown = true;
            SonosVolumeStatus = "";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read Sonos volume");
            if (versionAtRefreshStart == Interlocked.Read(ref _sonosVolumeUserVersion))
            {
                VolumeKnown = false;
                SonosVolumeStatus = "Could not read volume. Refresh to retry.";
            }
        }
    }

    private async Task ValidateTrayRoomAsync(SonosDevice room, CancellationToken ct)
    {
        try
        {
            var device = await _discovery.LookupAsync(room.Ip, room.Port, ct);
            if (string.Equals(device.Udn, room.Udn, StringComparison.OrdinalIgnoreCase))
            {
                var groups = await _topology.ResolveCoordinatorsAsync([device], ct);
                ct.ThrowIfCancellationRequested();
                if (groups.Any(room.MatchesPlaybackGroup)) return;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "Could not verify tray playback destination");
        }
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException("The selected room or group could not be verified. Rescan and choose a room to continue.");
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    public async Task StartAsync(TrayRoute? trayRoute, CancellationToken cancellationToken)
    {
        if (trayRoute != null && trayRoute != CurrentRoute)
        {
            ShowNotification("Selection changed", "Review the source and room before starting.",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
            return;
        }
        var speaker = SelectedSpeaker;
        if (speaker == null) return;
        if (IsProcessSourceSelected && SelectedProcess == null)
        {
            ErrorMessage = "Select an application before starting per-application capture.";
            ShowNotification("Source Required", ErrorMessage, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
            StartCommand.NotifyCanExecuteChanged();
            return;
        }

        try
        {
            // Commit the exact visible choice. Never broaden a failed process capture.
            var process = IsProcessSourceSelected ? SelectedProcess : null;
            _core.SetSource(IsProcessSourceSelected ? AudioSourceSelection.Process : AudioSourceSelection.WholeSystem,
                process == null ? null : new AudioSourceProcessSelection { Pid = process.Pid, Name = process.DisplayName });
            _core.BeginStart();
        }
        catch (InvalidOperationException ex)
        {
            Log.Debug(ex, "Start ignored (already running)");
            return;
        }

        try
        {
            IsErrorVisible = false;
            StateLabel = "Starting…";
            if (trayRoute != null)
            {
                await ValidateTrayRoomAsync(speaker, cancellationToken);
                if (trayRoute.Process is { } process)
                {
                    var showAll = ShowAllAudioSessions;
                    var sessions = await Task.Run(() =>
                        ProcessLoopbackSource.EnumerateActiveAudioProcessesWithDiagnostics(showAll), cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!sessions.Processes.Any(p => p.Pid == process.Pid &&
                        string.Equals(p.Name, process.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("The selected app is no longer available. Refresh apps and select it again.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (trayRoute != CurrentRoute)
                    throw new InvalidOperationException("The selection changed. Check the source and room before starting.");
            }
            await StartPipelineAsync(speaker, cancellationToken);
            _core.FinishStart();
            if (!Pipeline.Format.IsPcm() && Pipeline.EncoderBitRate > 0)
                EncoderLabel = $"AAC {Pipeline.EncoderBitRate / 1000} kbps";
            StateLabel = "Streaming";
            PlaybackTargetLabel = speaker.FriendlyName;

            UpdateInputFormatLabel();
            ShowEncoderFallbackNotice();
        }
        catch (Exception ex)
        {
            var cancelled = cancellationToken.IsCancellationRequested && ex is OperationCanceledException;
            if (!cancelled) Log.Error(ex, "Start failed");
            await StopPipelineAsync();
            if (cancelled) return;

            var message = IsProcessSourceSelected && trayRoute == null
                ? $"{ex.Message} Retry or explicitly select Whole system to share all PC audio."
                : ex.Message;
            ShowNotification("Stream Error", message, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    public void OpenLogsFolder()
    {
        try { _diagnostics.OpenLogsFolder(); }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to open logs folder");
            ShowNotification("Logs Error", $"Could not open logs folder: {ex.Message}", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        }
    }

    [RelayCommand]
    public Task CreateDiagnosticsPackageAsync()
    {
        try
        {
            var package = _diagnostics.CreatePackage(
                _core,
                Pipeline,
                Settings,
                string.IsNullOrWhiteSpace(ErrorMessage) ? null : ErrorMessage,
                LastAudioProcessEnumeration);
            DiagnosticsStatus = $"Diagnostics package created: {package}";
            Log.Information("Diagnostics package created at {Path}", package);
            _diagnostics.OpenDiagnosticsPackage(package);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to create diagnostics package");
            ShowNotification("Diagnostics Error", $"Could not create diagnostics package: {ex.Message}", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error);
        }

        return Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    public async Task StopAsync()
    {
        // Let Start unwind before tearing down the capture and server it owns.
        // Quit from the tray also awaits this command.
        if (_core.State == AppState.Starting)
        {
            StateLabel = "Stopping…";
            StartCommand.Cancel();
            if (StartCommand.ExecutionTask is { } pending) await pending;
            return;
        }

        if (_core.State == AppState.Streaming)
            await StopPipelineAsync();
    }

    private async Task StopPipelineAsync()
    {
        try
        {
            _core.BeginStop();
            StateLabel = "Stopping…";
            var speaker = _core.Selection.Speaker;
            await Pipeline.StopAsync(speaker);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Stop failed");
        }
        finally
        {
            if (_core.State == AppState.Stopping) _core.FinishStop();
            PlaybackTargetLabel = SelectedSpeakerLabel;
            InputFormatLabel = "—";
            EncoderLabel = SelectedFormat.DisplayName();
            ClientCount = 0;
            StateLabel = "Idle";
        }
    }

    private void UpdateInputFormatLabel()
    {
        if (Pipeline.CurrentMixFormat is MixFormat fmt)
            InputFormatLabel = $"{fmt.SampleRate} Hz · {fmt.Channels} ch · {fmt.BitsPerSample}-bit {(fmt.IsFloat ? "float" : "int")}";
    }

    private void ShowNotification(string title, string message, Microsoft.UI.Xaml.Controls.InfoBarSeverity severity)
    {
        NotificationTitle = title;
        ErrorMessage = message;
        NotificationSeverity = severity;
        IsErrorVisible = true;
    }
}
