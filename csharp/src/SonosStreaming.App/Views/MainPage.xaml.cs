using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SonosStreaming.App.ViewModels;
using SonosStreaming.Core.Audio;
using SonosStreaming.Core.State;

namespace SonosStreaming.App.Views;

public sealed partial class MainPage : Page
{
    private bool _isExtraWide;
    private (bool Sound, bool Spectrum) _panelsBeforeExtraWide;

    public MainViewModel ViewModel { get; }

    public MainPage()
    {
        ViewModel = App.Current.Services.GetRequiredService<MainViewModel>();
        DataContext = ViewModel;
        InitializeComponent();
        SpectrumDisplay.EffectiveViewportChanged += (_, args) =>
        {
            var view = args.EffectiveViewport;
            ViewModel.SpectrumInView = SpectrumPanel.IsExpanded && view.Width > 0 && view.Height > 0 &&
                view.Right > 0 && view.Bottom > 0 && view.Left < SpectrumDisplay.ActualWidth &&
                view.Top < SpectrumDisplay.ActualHeight;
        };
        LayoutStates.CurrentStateChanged += (_, args) => OnLayoutChanged(args.NewState == ExtraWide);
        SpectrumPanel.Collapsed += (_, _) => ViewModel.SpectrumInView = false;
        PlaybackScroll.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnPanePointerWheelChanged), true);
        PlaybackState.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            FrameworkElementAutomationPeer.FromElement(PlaybackState)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
        Notice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) =>
        {
            if (Notice.IsOpen) PlaybackScroll.ChangeView(null, 0, null, disableAnimation: true);
        });
        Loaded += async (_, _) => await ViewModel.RescanCommand.ExecuteAsync(null);
    }

    // Very wide windows have room for both settings panels, so open them there
    // and put them back the way the user had them when the window shrinks.
    private void OnLayoutChanged(bool extraWide)
    {
        if (extraWide == _isExtraWide) return;
        _isExtraWide = extraWide;
        if (extraWide)
            _panelsBeforeExtraWide = (SoundPanel.IsExpanded, SpectrumPanel.IsExpanded);
        SoundPanel.IsExpanded = extraWide || _panelsBeforeExtraWide.Sound;
        SpectrumPanel.IsExpanded = extraWide || _panelsBeforeExtraWide.Spectrum;
    }

    private void OnPanePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer) return;
        if (IsInsideOpenComboBox(e.OriginalSource as DependencyObject)) return;

        var delta = e.GetCurrentPoint(scrollViewer).Properties.MouseWheelDelta;
        if (delta == 0) return;

        var targetOffset = Math.Clamp(scrollViewer.VerticalOffset - delta, 0, scrollViewer.ScrollableHeight);
        if (Math.Abs(targetOffset - scrollViewer.VerticalOffset) < 0.1) return;

        scrollViewer.ChangeView(null, targetOffset, null, disableAnimation: true);
        e.Handled = true;
    }

    private static bool IsInsideOpenComboBox(DependencyObject? source)
    {
        for (var current = source; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ComboBox { IsDropDownOpen: true })
                return true;
        }

        return false;
    }

    private void WholeSystemRadio_Checked(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectSourceCommand.Execute(AudioSourceSelection.WholeSystem);
    }

    private void ProcessRadio_Checked(object sender, RoutedEventArgs e)
    {
        ViewModel.SelectSourceCommand.Execute(AudioSourceSelection.Process);
    }

    private void ErrorInfoBar_CloseButtonClick(InfoBar sender, object args)
    {
        ViewModel.IsErrorVisible = false;
    }

    private void QuitMenuItem_Click(object sender, RoutedEventArgs e)
    {
        App.Current.RequestQuit();
    }

    private void ThemeSystemMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ThemePreference = ThemePreference.System;
    }

    private void ThemeLightMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ThemePreference = ThemePreference.Light;
    }

    private void ThemeDarkMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ThemePreference = ThemePreference.Dark;
    }

    private async void AboutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "About RoomRelay",
            Content = ViewModel,
            ContentTemplate = (DataTemplate)Resources["AboutContent"],
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme,
            XamlRoot = XamlRoot,
        };

        await dialog.ShowAsync();
    }
}
