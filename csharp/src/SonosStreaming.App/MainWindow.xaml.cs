using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;
using SonosStreaming.App.ViewModels;
using SonosStreaming.Core.State;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;
using WinRT.Interop;

namespace SonosStreaming.App;

public sealed partial class MainWindow : Window
{
    // Effective (96 DPI) pixels. The process is PerMonitorV2 (app.manifest), so
    // these go through ScaleForDpi before reaching Win32, which wants physical pixels.
    private const int InitialWindowWidth = 880;
    private const int InitialWindowHeight = 660;
    private const int MinWindowWidth = 560;
    private const int MinWindowHeight = 480;
    private const uint WM_GETMINMAXINFO = 0x0024;
    private static readonly UIntPtr MinSizeSubclassId = new(1);

    private bool _exiting;
    private Grid? _root;
    private Grid? _titleBar;
    private SubclassProc? _subclassProc;

    public void MarkExiting() => _exiting = true;

    public MainWindow()
    {
        this.Title = "RoomRelay";
        ExtendsContentIntoTitleBar = true;

        SystemBackdrop = new MicaBackdrop();
        var vm = App.Current.Services.GetRequiredService<MainViewModel>();

        var appWindow = GetAppWindow();
        if (appWindow != null)
        {
            var dpi = PInvoke.GetDpiForWindow(new Windows.Win32.Foundation.HWND(Hwnd));
            // Fit the work area even on a scaled laptop display with a visible taskbar.
            var work = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var width = Math.Min(ScaleForDpi(InitialWindowWidth, dpi), work.Width);
            var height = Math.Min(ScaleForDpi(InitialWindowHeight, dpi), work.Height);
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height));
            var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "sonos-streaming.ico");
            if (System.IO.File.Exists(iconPath))
            {
                try { appWindow.SetIcon(iconPath); } catch { }
            }
        }
        InstallMinSizeHook();

        _root = new Grid { RequestedTheme = ToElementTheme(vm.ThemePreference) };
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _titleBar = BuildTitleBar();
        Grid.SetRow(_titleBar, 0);
        _root.Children.Add(_titleBar);

        var page = new Views.MainPage();
        Grid.SetRow(page, 1);
        _root.Children.Add(page);
        this.Content = _root;
        SetTitleBar(_titleBar);
        ApplyTheme(vm.ThemePreference);
        vm.ThemePreferenceChanged += (_, _) => ApplyTheme(vm.ThemePreference);

        Closed += OnClosed;
    }

    private static Grid BuildTitleBar()
    {
        var bar = new Grid
        {
            Height = 40,
            Padding = new Thickness(16, 0, 138, 0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            ColumnSpacing = 10,
        };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        const int iconSize = 24;
        var icon = new Image
        {
            Width = iconSize,
            Height = iconSize,
            VerticalAlignment = VerticalAlignment.Center,
            Source = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = iconSize,
                UriSource = new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "roomrelay-mark.png")),
            },
        };
        Grid.SetColumn(icon, 0);
        bar.Children.Add(icon);

        var title = new TextBlock
        {
            Text = "RoomRelay",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        };
        Grid.SetColumn(title, 1);
        bar.Children.Add(title);

        return bar;
    }

    private void ApplyTheme(ThemePreference preference)
    {
        if (_root != null)
            _root.RequestedTheme = ToElementTheme(preference);
        ApplyTitleBarColors(preference);
    }

    private void ApplyTitleBarColors(ThemePreference preference)
    {
        var appWindow = GetAppWindow();
        if (appWindow == null) return;

        appWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        appWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        if (preference == ThemePreference.System)
        {
            appWindow.TitleBar.ButtonForegroundColor = null;
            appWindow.TitleBar.ButtonInactiveForegroundColor = null;
        }
        else
        {
            var dark = preference == ThemePreference.Dark;
            appWindow.TitleBar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            appWindow.TitleBar.ButtonInactiveForegroundColor = dark ? Microsoft.UI.Colors.Gray : Microsoft.UI.Colors.DimGray;
        }
    }

    private static ElementTheme ToElementTheme(ThemePreference preference) => preference switch
    {
        ThemePreference.Light => ElementTheme.Light,
        ThemePreference.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    public IntPtr Hwnd { get; private set; }

    public void CacheHwnd()
    {
        Hwnd = WindowNative.GetWindowHandle(this);
    }

    public void HideToTray()
    {
        var appWindow = GetAppWindow();
        appWindow?.Hide();
    }

    public void RestoreFromTray()
    {
        var appWindow = GetAppWindow();
        appWindow?.Show();
        // SW_RESTORE would also un-maximize a window that was maximized when hidden.
        if (appWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            PInvoke.ShowWindow(new Windows.Win32.Foundation.HWND(Hwnd), SHOW_WINDOW_CMD.SW_RESTORE);
        PInvoke.SetForegroundWindow(new Windows.Win32.Foundation.HWND(Hwnd));
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_exiting) return;
        args.Handled = true;
        HideToTray();
    }

    private AppWindow? GetAppWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        Hwnd = hwnd;
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        return AppWindow.GetFromWindowId(windowId);
    }

    private void InstallMinSizeHook()
    {
        if (Hwnd == IntPtr.Zero || _subclassProc != null) return;
        _subclassProc = MinSizeSubclassProc;
        SetWindowSubclass(Hwnd, _subclassProc, MinSizeSubclassId, UIntPtr.Zero);
    }

    private IntPtr MinSizeSubclassProc(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam, UIntPtr idSubclass, UIntPtr refData)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            // Read the DPI per message: it changes when the window moves to a
            // monitor with a different scale factor.
            var dpi = PInvoke.GetDpiForWindow(new Windows.Win32.Foundation.HWND(hwnd));
            var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            info.ptMinTrackSize.X = ScaleForDpi(MinWindowWidth, dpi);
            info.ptMinTrackSize.Y = ScaleForDpi(MinWindowHeight, dpi);
            Marshal.StructureToPtr(info, lParam, false);
            return IntPtr.Zero;
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    // GetDpiForWindow returns 0 for an invalid handle; fall back to 100% then.
    private static int ScaleForDpi(int value, uint dpi) =>
        dpi == 0 ? value : (int)Math.Round(value * dpi / 96.0);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam);

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }
}
