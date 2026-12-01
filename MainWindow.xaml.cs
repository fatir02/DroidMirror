using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DroidMirror;

public partial class MainWindow : Window
{
    private readonly AdbClient _adb = new();
    private readonly ObservableCollection<DeviceInfo> _visibleDevices = [];
    private readonly ObservableCollection<PhoneNotification> _notifications = [];
    private readonly DispatcherTimer _deviceTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _notificationTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _clipboardTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly string _settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DroidMirror", "settings.json");
    private List<DeviceInfo> _allDevices = [];
    private MirrorSession? _mirror;
    private ClipboardBridge? _clipboardBridge;
    private string? _lastWindowsText;
    private string? _lastAndroidText;
    private bool _syncingClipboard;
    private bool _clipboardEnabled = true;
    private string _filter = "all";
    private string _displayedFilter = "";
    private string _dialog = "";
    private bool _pairMode;
    private bool _refreshing;
    private bool _checkingNotifications;
    private bool _stopping;
    private HashSet<string>? _previousNotificationKeys;
    private Point? _pointerStart;
    private Point? _lastTouchPoint;
    private Point? _pendingMove;
    private Task? _touchDownTask;
    private Task? _moveTask;
    private DateTime _pointerTime;

    public MainWindow()
    {
        InitializeComponent();
        DeviceList.ItemsSource = _visibleDevices;
        NotificationList.ItemsSource = _notifications;
        LoadSettings();
        UpdateFilterButtons();
        UpdateReady();
        _deviceTimer.Tick += async (_, _) => await RefreshDevicesAsync();
        _notificationTimer.Tick += async (_, _) => await RefreshNotificationsAsync();
        _toastTimer.Tick += (_, _) => { Toast.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };
        _clipboardTimer.Tick += async (_, _) => await SyncClipboardAsync();
        Loaded += async (_, _) =>
        {
            await RefreshDevicesAsync();
            _deviceTimer.Start();
            _notificationTimer.Start();
        };
    }

    private DeviceInfo? Selected => DeviceList.SelectedItem as DeviceInfo;

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                _adb.ConfiguredPath = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_settingsPath))?.GetValueOrDefault("adbPath") ?? "";
        }
        catch (Exception exception) { Log($"Settings: {exception.Message}"); }
    }

    private void SaveSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(new Dictionary<string, string> { ["adbPath"] = _adb.ConfiguredPath }));
    }

    private void Log(string line)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => Log(line)); return; }
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {line}{Environment.NewLine}");
        if (LogBox.Text.Length > 30000) LogBox.Text = LogBox.Text[^20000..];
        LogBox.ScrollToEnd();
    }

    private void Error(Exception exception)
    {
        Log($"ERROR: {exception.Message}");
        StatusText.Text = exception.Message;
        LogExpander.IsExpanded = true;
    }

    private async Task RefreshDevicesAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var devices = await _adb.DevicesAsync();
            if (_allDevices.SequenceEqual(devices) && _displayedFilter == _filter)
            {
                StatusText.Text = _mirror is null ? $"ADB: Running · {devices.Count} device(s)" : $"Mirroring active · {_mirror.Serial}";
                return;
            }
            _allDevices = devices;
            _displayedFilter = _filter;
            var serial = Selected?.Serial;
            var filtered = devices.Where(device => _filter == "all" || device.Transport == _filter).ToList();
            _visibleDevices.Clear();
            foreach (var device in filtered) _visibleDevices.Add(device);
            DeviceList.SelectedItem = _visibleDevices.FirstOrDefault(device => device.Serial == serial);
            StatusText.Text = _mirror is null ? $"ADB: Running · {devices.Count} device(s)" : $"Mirroring active · {_mirror.Serial}";
            UpdateReady();
        }
        catch (Exception exception) { Error(exception); }
        finally { _refreshing = false; }
    }

    private void UpdateReady()
    {
        var device = Selected;
        HeaderTitle.Text = device?.Model ?? "Mirror";
        ReadyTitle.Text = device is null ? "Select a device" : device.State == "device" ? "Ready to mirror" : device.State;
        ReadyDetail.Text = device is null ? "Connect an Android device via USB or Wi-Fi." : $"{device.Model} · {device.Serial}";
        StartButton.Visibility = device is null ? Visibility.Collapsed : Visibility.Visible;
        StartButton.IsEnabled = device?.State == "device";
        SwitchWifiButton.Visibility = device?.Transport == "usb" && device.State == "device" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateFilterButtons()
    {
        foreach (var button in new[] { AllFilter, UsbFilter, WifiFilter })
            button.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(button.Tag?.ToString() == _filter ? "#35353a" : "#222226"));
    }

    private async Task RefreshNotificationsAsync()
    {
        if (_checkingNotifications || Selected?.State != "device") return;
        var serial = Selected.Serial;
        _checkingNotifications = true;
        try
        {
            var items = await _adb.NotificationsAsync(serial);
            if (Selected?.Serial != serial) return;
            var keys = items.Select(item => item.Key).ToHashSet();
            if (_previousNotificationKeys is not null)
            {
                var incoming = items.FirstOrDefault(item => !_previousNotificationKeys.Contains(item.Key));
                if (incoming is not null) ShowToast(incoming);
            }
            _previousNotificationKeys = keys;
            _notifications.Clear();
            foreach (var item in items) _notifications.Add(item);
            NotificationCount.Text = items.Count.ToString();
        }
        catch (Exception exception) { Log($"Notifications: {exception.Message}"); }
        finally { _checkingNotifications = false; }
    }

    private void ShowToast(PhoneNotification notification)
    {
        ToastApp.Text = notification.Package;
        ToastTitle.Text = string.IsNullOrEmpty(notification.Title) ? "New notification" : notification.Title;
        ToastMessage.Text = notification.Text;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop(); _toastTimer.Start();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshDevicesAsync();
    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        _filter = (sender as Button)?.Tag?.ToString() ?? "all";
        UpdateFilterButtons();
        _ = RefreshDevicesAsync();
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _previousNotificationKeys = null;
        _notifications.Clear();
        NotificationCount.Text = "0";
        UpdateReady();
        _ = RefreshNotificationsAsync();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var device = Selected;
        if (device is null || device.State != "device") return;
        StartButton.IsEnabled = false;
        try
        {
            var (width, height) = await _adb.SizeAsync(device.Serial);
            var session = await Task.Run(() => new MirrorSession(_adb, device.Serial, width, height));
            _mirror = session;
            session.Log += Log;
            session.Ended += () => Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_mirror, session) && !_stopping) { Log("Android video stream ended."); StopMirror(); }
            });
            PhoneImage.Source = session.AttachVideo(Dispatcher);
            PhoneVideo.Visibility = Visibility.Visible;
            ReadyPanel.Visibility = Visibility.Collapsed;
            ControlBar.Visibility = Visibility.Visible;
            DeviceList.IsHitTestVisible = false;
            await Task.Run(session.Start);
            StatusText.Text = $"Mirroring active · {device.Serial}";
            Log($"Started Android H.264 stream ({session.VideoWidth}×{session.VideoHeight}).");
            try
            {
                var bridge = await ClipboardBridge.StartAsync(_adb, device.Serial);
                if (!ReferenceEquals(_mirror, session)) { bridge.Dispose(); return; }
                _lastWindowsText = ReadWindowsClipboard();
                _lastAndroidText = await bridge.GetTextAsync();
                _clipboardBridge = bridge;
                _clipboardEnabled = true;
                ClipboardButton.Content = "Clipboard On";
                ClipboardButton.IsEnabled = true;
                _clipboardTimer.Start();
                Log("Text clipboard sync active.");
            }
            catch (Exception exception) { ClipboardButton.Content = "Clipboard unavailable"; ClipboardButton.IsEnabled = false; Log($"Clipboard sync unavailable: {exception.Message}"); }
        }
        catch (Exception exception) { Error(exception); StopMirror(); }
        finally { StartButton.IsEnabled = true; }
    }

    private void StopMirror()
    {
        if (_stopping) return;
        _stopping = true;
        _clipboardTimer.Stop();
        _clipboardBridge?.Dispose();
        _clipboardBridge = null;
        _clipboardEnabled = false;
        var session = _mirror;
        _mirror = null;
        if (session is not null)
        {
            PhoneVideo.Visibility = Visibility.Collapsed;
            _ = FinishStopMirrorAsync(session);
        }
        else FinishStopMirrorUi(null);
    }

    private async Task FinishStopMirrorAsync(MirrorSession session)
    {
        // Stop the decoder before detaching it from WPF's VideoView. Both operations
        // can wait on one another if they run concurrently on different threads.
        try { await Task.Run(session.Dispose); }
        catch (Exception exception) { Log($"Video cleanup: {exception.Message}"); }
        FinishStopMirrorUi(session);
    }

    private void FinishStopMirrorUi(MirrorSession? session)
    {
        PhoneImage.Source = null;
        PhoneVideo.Visibility = Visibility.Collapsed;
        ControlBar.Visibility = Visibility.Collapsed;
        ReadyPanel.Visibility = Visibility.Visible;
        DeviceList.IsHitTestVisible = true;
        StatusText.Text = "ADB: Running · Discovery active";
        _stopping = false;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopMirror();

    private Point? ToPhone(Point point)
    {
        if (_mirror is null) return null;
        var viewWidth = VideoInput.ActualWidth;
        var viewHeight = VideoInput.ActualHeight;
        if (viewWidth <= 0 || viewHeight <= 0) return null;
        var scale = Math.Min(viewWidth / _mirror.VideoWidth, viewHeight / _mirror.VideoHeight);
        var width = _mirror.VideoWidth * scale;
        var height = _mirror.VideoHeight * scale;
        var left = (viewWidth - width) / 2;
        var top = (viewHeight - height) / 2;
        if (point.X < left || point.X > left + width || point.Y < top || point.Y > top + height) return null;
        return new Point(Math.Clamp((point.X - left) / width * _mirror.Width, 0, _mirror.Width - 1), Math.Clamp((point.Y - top) / height * _mirror.Height, 0, _mirror.Height - 1));
    }

    private void VideoInput_Down(object sender, MouseButtonEventArgs e)
    {
        VideoInput.Focus();
        _pointerStart = ToPhone(e.GetPosition(VideoInput));
        _lastTouchPoint = _pointerStart;
        _pendingMove = null;
        _pointerTime = DateTime.UtcNow;
        if (_pointerStart is { } point)
        {
            _clipboardTimer.Stop();
            VideoInput.CaptureMouse();
            _touchDownTask = _clipboardBridge?.TouchAsync("DOWN", (int)point.X, (int)point.Y);
        }
    }

    private void VideoInput_Move(object sender, MouseEventArgs e)
    {
        if (_pointerStart is null || e.LeftButton != MouseButtonState.Pressed || _clipboardBridge is not { } bridge) return;
        _pendingMove = ToPhone(e.GetPosition(VideoInput));
        if (_pendingMove is not null) _lastTouchPoint = _pendingMove;
        if (_pendingMove is not null && (_moveTask is null || _moveTask.IsCompleted)) _moveTask = SendMovesAsync(bridge);
    }

    private async Task SendMovesAsync(ClipboardBridge bridge)
    {
        while (_pointerStart is not null && _pendingMove is { } point)
        {
            _pendingMove = null;
            try
            {
                if (_touchDownTask is not null) await _touchDownTask;
                await bridge.TouchAsync("MOVE", (int)point.X, (int)point.Y);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                _pendingMove = null;
                break;
            }
        }
    }

    private async void VideoInput_Up(object sender, MouseButtonEventArgs e)
    {
        var start = _pointerStart;
        _pointerStart = null;
        _pendingMove = null;
        VideoInput.ReleaseMouseCapture();
        var end = ToPhone(e.GetPosition(VideoInput)) ?? _lastTouchPoint ?? start;
        var serial = _mirror?.Serial;
        if (start is null || end is null || serial is null) return;
        try
        {
            if (_touchDownTask is not null && _clipboardBridge is { } bridge)
            {
                await _touchDownTask;
                if (_moveTask is not null) await _moveTask;
                await bridge.TouchAsync("UP", (int)end.Value.X, (int)end.Value.Y);
            }
            else if ((end.Value - start.Value).Length < 18) await _adb.TapAsync(serial, (int)end.Value.X, (int)end.Value.Y);
            else await _adb.SwipeAsync(serial, (int)start.Value.X, (int)start.Value.Y, (int)end.Value.X, (int)end.Value.Y, (int)(DateTime.UtcNow - _pointerTime).TotalMilliseconds);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            Log($"Direct touch unavailable: {exception.Message}");
            try { await _adb.SwipeAsync(serial, (int)start.Value.X, (int)start.Value.Y, (int)end.Value.X, (int)end.Value.Y, (int)(DateTime.UtcNow - _pointerTime).TotalMilliseconds); }
            catch (Exception fallbackException) { Error(fallbackException); }
        }
        finally
        {
            _touchDownTask = null;
            _moveTask = null;
            if (_clipboardEnabled && _clipboardBridge is not null) _clipboardTimer.Start();
        }
    }

    private async void Key_Click(object sender, RoutedEventArgs e)
    {
        if (_mirror is not { } session || sender is not Button button) return;
        var key = button.Tag?.ToString() ?? "";
        try
        {
            if (_clipboardBridge is { } bridge) await bridge.KeyAsync(key);
            else await _adb.KeyAsync(session.Serial, key);
        }
        catch (IOException) { try { await _adb.KeyAsync(session.Serial, key); } catch (Exception exception) { Error(exception); } }
        catch (Exception exception) { Error(exception); }
    }

    private static string? ReadWindowsClipboard()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (ExternalException) { return null; }
    }

    private async Task SyncClipboardAsync()
    {
        if (_syncingClipboard || _clipboardBridge is not { } bridge) return;
        _syncingClipboard = true;
        try
        {
            var windowsText = ReadWindowsClipboard();
            if (windowsText is not null && windowsText != _lastWindowsText)
            {
                await bridge.SetTextAsync(windowsText);
                _lastWindowsText = windowsText;
                _lastAndroidText = windowsText;
                return;
            }
            var androidText = await bridge.GetTextAsync();
            if (androidText is not null && androidText != _lastAndroidText)
            {
                _lastAndroidText = androidText;
                if (androidText != windowsText)
                {
                    Clipboard.SetText(androidText);
                    _lastWindowsText = androidText;
                }
            }
        }
        catch (Exception exception)
        {
            _clipboardTimer.Stop();
            _clipboardEnabled = false;
            ClipboardButton.Content = "Clipboard unavailable";
            ClipboardButton.IsEnabled = false;
            Log($"Clipboard sync stopped: {exception.Message}");
        }
        finally { _syncingClipboard = false; }
    }

    private async void VideoInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (_mirror is not { } session || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key is not (Key.V or Key.C)) return;
        e.Handled = true;
        try
        {
            if (e.Key == Key.V)
            {
                var text = ReadWindowsClipboard();
                if (text is not null && _clipboardEnabled && _clipboardBridge is { } bridge)
                {
                    await bridge.SetTextAsync(text);
                    _lastWindowsText = _lastAndroidText = text;
                }
            }
            var key = e.Key == Key.V ? "KEYCODE_PASTE" : "KEYCODE_COPY";
            if (_clipboardBridge is { } control) await control.KeyAsync(key);
            else await _adb.KeyAsync(session.Serial, key);
        }
        catch (Exception exception) { Error(exception); }
    }

    private void VideoInput_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _mirror is not null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void VideoInput_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_mirror is not { } session || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        await TransferFilesAsync(session.Serial, paths);
    }

    private async void SendFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_mirror is not { } session) return;
        var picker = new OpenFileDialog { Multiselect = true, Title = "Send files to Android Download/DroidMirror" };
        if (picker.ShowDialog(this) == true) await TransferFilesAsync(session.Serial, picker.FileNames);
    }

    private async Task TransferFilesAsync(string serial, string[] paths)
    {
        try
        {
            foreach (var path in paths) await _adb.PushToDownloadsAsync(serial, path);
            ToastApp.Text = "DroidMirror";
            ToastTitle.Text = "File transferred";
            ToastMessage.Text = $"{paths.Length} item(s) saved in Download/DroidMirror on the phone.";
            Toast.Visibility = Visibility.Visible;
            _toastTimer.Stop(); _toastTimer.Start();
            Log($"Transferred {paths.Length} item(s) to Android Download/DroidMirror.");
        }
        catch (Exception exception) { Error(exception); }
    }

    private async void Clipboard_Click(object sender, RoutedEventArgs e)
    {
        if (_clipboardBridge is not { } bridge) return;
        if (_clipboardEnabled)
        {
            _clipboardEnabled = false;
            _clipboardTimer.Stop();
            ClipboardButton.Content = "Clipboard Off";
        }
        else
        {
            try
            {
                _lastWindowsText = ReadWindowsClipboard();
                _lastAndroidText = await bridge.GetTextAsync();
                _clipboardEnabled = true;
                _clipboardTimer.Start();
                ClipboardButton.Content = "Clipboard On";
            }
            catch (Exception exception) { Error(exception); }
        }
    }

    private async void SwitchWifi_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } device) return;
        try { Log(await _adb.UsbToWifiAsync(device.Serial)); await RefreshDevicesAsync(); }
        catch (Exception exception) { Error(exception); }
    }

    private void NotificationsToggle_Click(object sender, RoutedEventArgs e)
    {
        var showing = NotificationPanel.Visibility == Visibility.Visible;
        NotificationPanel.Visibility = showing ? Visibility.Collapsed : Visibility.Visible;
        NotificationColumn.Width = new GridLength(showing ? 0 : 260);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        _dialog = "settings";
        AdbPathBox.Text = _adb.ConfiguredPath;
        DialogTitle.Text = "Settings";
        SettingsPanel.Visibility = Visibility.Visible;
        WifiPanel.Visibility = Visibility.Collapsed;
        DialogConfirm.Content = "Save";
        DialogOverlay.Visibility = Visibility.Visible;
    }

    private void ConnectWifi_Click(object sender, RoutedEventArgs e)
    {
        _dialog = "wifi";
        _pairMode = false;
        UpdateWifiMode();
        DialogTitle.Text = "Connect Wi-Fi Device";
        SettingsPanel.Visibility = Visibility.Collapsed;
        WifiPanel.Visibility = Visibility.Visible;
        DialogOverlay.Visibility = Visibility.Visible;
    }

    private void UpdateWifiMode()
    {
        PairCodeLabel.Visibility = _pairMode ? Visibility.Visible : Visibility.Collapsed;
        PairCodeBox.Visibility = _pairMode ? Visibility.Visible : Visibility.Collapsed;
        DialogConfirm.Content = _pairMode ? "Pair Device" : "Connect";
        WifiHelp.Text = _pairMode ? "Pair using the code shown in Android Wireless debugging, then connect with its device address." : "Use the address shown in Android Wireless debugging.";
        ConnectMode.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_pairMode ? "#29292e" : "#35353a"));
        PairMode.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_pairMode ? "#35353a" : "#29292e"));
    }

    private void ConnectMode_Click(object sender, RoutedEventArgs e) { _pairMode = false; UpdateWifiMode(); }
    private void PairMode_Click(object sender, RoutedEventArgs e) { _pairMode = true; UpdateWifiMode(); }
    private void DialogCancel_Click(object sender, RoutedEventArgs e) => DialogOverlay.Visibility = Visibility.Collapsed;
    private void DialogOverlay_MouseDown(object sender, MouseButtonEventArgs e) { if (ReferenceEquals(e.OriginalSource, DialogOverlay)) DialogOverlay.Visibility = Visibility.Collapsed; }
    private void DialogContent_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private async void DialogConfirm_Click(object sender, RoutedEventArgs e)
    {
        DialogConfirm.IsEnabled = false;
        try
        {
            if (_dialog == "settings") { _adb.ConfiguredPath = AdbPathBox.Text.Trim(); SaveSettings(); await RefreshDevicesAsync(); }
            else if (_dialog == "wifi")
            {
                var result = _pairMode ? await _adb.PairAsync(AddressBox.Text, PairCodeBox.Text) : await _adb.ConnectAsync(AddressBox.Text);
                Log(result); await RefreshDevicesAsync();
            }
            DialogOverlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception exception) { Error(exception); }
        finally { DialogConfirm.IsEnabled = true; }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _deviceTimer.Stop(); _notificationTimer.Stop(); _toastTimer.Stop(); _clipboardTimer.Stop();
        StopMirror();
    }
}
