using System.Runtime.InteropServices;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using Microsoft.UI.Xaml;
using SonosStreaming.Core.Network;
using SonosStreaming.App.ViewModels;
using Serilog;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace SonosStreaming.App.Tray;

public sealed class TrayIconHost : IDisposable
{
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    private TaskbarIcon? _icon;
    private System.Drawing.Icon? _trayImage;
    private Window? _window;
    private MainViewModel? _viewModel;

    public void Setup(Window window, MainViewModel vm)
    {
        _window = window;
        _icon = new TaskbarIcon();

        _viewModel = vm;
        UpdateTooltip(vm);
        vm.PropertyChanged += OnViewModelChanged;
        _icon.NoLeftClickDelay = true;
        _icon.LeftClickCommand = new RelayTrayCommand(() => RestoreWindow());
        _icon.RightClickCommand = new RelayTrayCommand(() => ShowPopupMenu(vm));

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "sonos-streaming.ico");
        if (File.Exists(iconPath))
        {
            try
            {
                // Select the ICO frame for the system tray, independent of the main window's monitor.
                var size = PInvoke.GetSystemMetricsForDpi(SYSTEM_METRICS_INDEX.SM_CXSMICON, PInvoke.GetDpiForSystem());
                _trayImage = new System.Drawing.Icon(iconPath, size, size);
                _icon.Icon = _trayImage;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to load tray icon from {Path}", iconPath);
            }
        }
        else
        {
            Log.Warning("Tray icon file not found at {Path}", iconPath);
        }

        _icon.ForceCreate();
    }

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_viewModel is { } vm && args.PropertyName is nameof(vm.StateLabel) or nameof(vm.RouteLabel))
            UpdateTooltip(vm);
    }

    private void UpdateTooltip(MainViewModel vm)
    {
        var text = $"RoomRelay · {vm.StateLabel}\n{vm.RouteLabel}";
        if (_icon != null) _icon.ToolTipText = text.Length <= 127 ? text : text[..126] + "…";
    }

    private void ShowPopupMenu(MainViewModel vm)
    {
        if (_window is not MainWindow mw) return;
        if (!GetCursorPos(out var pt)) return;
        try
        {
            // Snapshot the current session on right-click. Native menus use & for access keys.
            var menu = new PopupMenu();
            var route = vm.CurrentRoute;
            menu.Items.Add(new PopupMenuItem(MenuText(vm.RouteLabel), (_, _) => RestoreWindow()));
            if (vm.IsNotStreaming)
            {
                menu.Items.Add(new PopupMenuItem("Start streaming", async (_, _) =>
                {
                    if (!vm.StartCommand.CanExecute(route))
                    {
                        RestoreWindow();
                        return;
                    }
                    await vm.StartCommand.ExecuteAsync(route);
                    if (vm.IsErrorVisible) RestoreWindow();
                }) { Enabled = vm.StartCommand.CanExecute(route) });
                menu.Items.Add(BuildRoomPicker(vm));
            }
            else
            {
                menu.Items.Add(new PopupMenuItem(vm.PlaybackAction, (_, _) =>
                {
                    if (vm.StopCommand.CanExecute(null)) _ = vm.StopCommand.ExecuteAsync(null);
                }) { Enabled = vm.CanStop });
            }
            if (route.Room is { } room)
                menu.Items.Add(BuildVolumeMenu(vm, room));
            menu.Items.Add(new PopupMenuSeparator());
            menu.Items.Add(new PopupMenuItem("Show app", (_, _) => RestoreWindow()));
            menu.Items.Add(new PopupMenuItem("Open logs folder", (_, _) => vm.OpenLogsFolderCommand.Execute(null)));
            menu.Items.Add(new PopupMenuItem("Create diagnostics package", (_, _) => _ = vm.CreateDiagnosticsPackageCommand.ExecuteAsync(null)));
            menu.Items.Add(new PopupMenuSeparator());
            menu.Items.Add(new PopupMenuItem("Quit", (_, _) => App.Current.RequestQuit()));
            menu.Show(mw.Hwnd, pt.X, pt.Y);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to show tray popup menu");
        }
    }

    private static string MenuText(string text) => text.Replace("&", "&&").ReplaceLineEndings(" ").Replace('\t', ' ');

    private PopupSubMenu BuildRoomPicker(MainViewModel vm)
    {
        var rooms = new PopupSubMenu("Choose room");
        foreach (var room in vm.Speakers)
        {
            rooms.Items.Add(new PopupMenuItem(MenuText(room.FriendlyName), (_, _) =>
            {
                if (vm.CanEditRooms && vm.Speakers.Contains(room)) vm.SelectedSpeaker = room;
            }) { Checked = room == vm.SelectedSpeaker, Enabled = vm.CanEditRooms });
        }
        if (vm.Speakers.Count > 0) rooms.Items.Add(new PopupMenuSeparator());
        rooms.Items.Add(new PopupMenuItem("Rescan rooms", async (_, _) =>
        {
            if (!vm.CanEditRooms) return;
            await vm.RescanCommand.ExecuteAsync(null);
            if (vm.Speakers.Count == 0) RestoreWindow();
        }) { Enabled = vm.CanEditRooms });
        return rooms;
    }

    private PopupSubMenu BuildVolumeMenu(MainViewModel vm, SonosDevice room)
    {
        var volume = new PopupSubMenu($"Room volume   {vm.RoomVolumeLabel}");
        foreach (var step in new[] { 5, -5 })
        {
            volume.Items.Add(new PopupMenuItem(step > 0 ? "Volume up (+5)" : "Volume down (−5)", async (_, _) =>
            {
                if (vm.SelectedSpeaker != room || !vm.AdjustRoomVolumeCommand.CanExecute(step)) return;
                await vm.AdjustRoomVolumeCommand.ExecuteAsync(step);
                if (vm.SelectedSpeaker == room && !vm.VolumeKnown) RestoreWindow();
            }) { Enabled = vm.AdjustRoomVolumeCommand.CanExecute(step) });
        }
        volume.Items.Add(new PopupMenuItem("Refresh volume", async (_, _) =>
        {
            if (vm.SelectedSpeaker == room && vm.RefreshSonosVolumeCommand.CanExecute(null))
                await vm.RefreshSonosVolumeCommand.ExecuteAsync(null);
        }) { Enabled = vm.RefreshSonosVolumeCommand.CanExecute(null) });
        return volume;
    }

    private void RestoreWindow()
    {
        if (_window is MainWindow mw)
        {
            mw.RestoreFromTray();
        }
    }

    public void Dispose()
    {
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelChanged;
        _viewModel = null;
        _icon?.Dispose();
        _trayImage?.Dispose();
    }

    private sealed class RelayTrayCommand : System.Windows.Input.ICommand
    {
        private readonly Action _action;
        public RelayTrayCommand(Action action) => _action = action;
#pragma warning disable CS0067 // Required by ICommand but never subscribed
        public event EventHandler? CanExecuteChanged;
#pragma warning restore CS0067
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _action();
    }
}
