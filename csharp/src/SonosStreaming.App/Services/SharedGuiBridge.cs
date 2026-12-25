using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SonosStreaming.App.ViewModels;
using SonosStreaming.Core.Pipeline;

namespace SonosStreaming.App.Services;

// The UI pulls the newest snapshot. A busy dispatcher never queues old frames.
public sealed class SharedGuiBridge(MainViewModel vm) : IDisposable
{
    private readonly float[] _silentSpectrum = new float[64];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private bool _disposed;

    public void Initialize(Window window)
    {
        void UpdateVisibility()
        {
            // WinUI can deliver a final visibility event after the window is closed.
            if (_disposed) return;
            vm.WindowVisible = window.Visible &&
                window.AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };
            UpdateTimer();
        }

        window.VisibilityChanged += (_, _) => UpdateVisibility();
        window.AppWindow.Changed += (_, args) =>
        {
            if (args.DidSizeChange || args.DidPresenterChange || args.DidVisibilityChange)
                UpdateVisibility();
        };
        UpdateVisibility();
    }

    public void BindPipeline(PipelineRunner pipeline)
    {
        _timer.Tick += (_, _) =>
        {
            pipeline.AnalyzeSpectrum = vm.SpectrumInView;
            vm.ClientCount = pipeline.ClientCount;
            var signal = pipeline.HasRecentSignal;
            vm.InputSilent = vm.ClientCount > 0 && !signal &&
                pipeline.FirstClientAtUtc is DateTime first && DateTime.UtcNow - first > TimeSpan.FromSeconds(5);
            vm.VuL = signal ? pipeline.VuMeter.RmsL : 0;
            vm.VuR = signal ? pipeline.VuMeter.RmsR : 0;
            vm.IsClipping = signal && pipeline.IsClipping;
            if (vm.SpectrumInView) vm.Spectrum = signal ? pipeline.SpectrumAnalyzer.Snapshot : _silentSpectrum;
        };
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.StateLabel)) UpdateTimer();
        };
    }

    private void UpdateTimer()
    {
        if (!_disposed && vm.WindowVisible && vm.StateLabel == "Streaming")
        {
            _timer.Start();
            return;
        }

        _timer.Stop();
        vm.Pipeline.AnalyzeSpectrum = false;
        if (vm.StateLabel == "Idle")
        {
            vm.ClientCount = 0;
            vm.InputSilent = vm.IsClipping = false;
            vm.VuL = vm.VuR = 0;
            vm.Spectrum = vm.Pipeline.SpectrumAnalyzer.Snapshot;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        vm.WindowVisible = false;
        vm.Pipeline.AnalyzeSpectrum = false;
    }
}
