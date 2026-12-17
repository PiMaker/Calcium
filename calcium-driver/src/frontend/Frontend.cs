using System.Drawing;
using Win32.SimpleGui;

public class Frontend : IDisposable
{
    // dark theme
    static readonly Color BackgroundColor = Color.FromArgb(255, 48, 48, 48);
    static readonly Color ElementColor = Color.FromArgb(255, 64, 64, 64);
    static readonly Color ForegroundColor = Color.White;
    static readonly Color MutedColor = Color.FromArgb(160, 160, 160);

    readonly Thread _thread;
    readonly ManualResetEventSlim _windowCreated = new(false, 0);
    volatile Window _window;
    volatile bool _closeConfirmed; // set by Dispose to bypass the close confirmation

    ListBox _deviceList;
    Label _helpText;
    Button _calibrateButton;
    Label _speedLabel;
    Slider _speedSlider;
    Label _versionLabel;

    readonly TextBuffer _rowBuffer = new(512);
    KeyValuePair<uint, Device>[] _deviceSnapshot = [];
    int _deviceSnapshotCount;
    DateTimeOffset? _lastSpeedChange;
    volatile float _lastCalibrationProgress;
    volatile bool _playDing;

    enum CalibrationStatus { NoTrackerSelected, WaitingForTracker, Calibrating, CalibrationNeeded, Calibrated }

    public Frontend()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Calcium Frontend" };
        _thread.SetApartmentState(ApartmentState.STA); // Win32 UI thread
        _thread.Start();
    }

    void Run()
    {
        try
        {
            Application.EnableHiDPISupportForCurrentProcess();
            Application.EnableVisualStylesForCurrentThread();
            Application.EnableDarkMode();

            using var icon = new Win32.SimpleGui.Icon(Icon.Data);
            using var fontUI = new Font("Segoe UI", 12f);
            using var fontSmall = new Font("Segoe UI", 9f);
            using var fontMono = new Font("Consolas", 15f);

            var state = State.Current;
            var window = new Window("Calcium", 718, 442, fontUI, icon, initiallyVisible: !state.MinimizeToTray)
            {
                CanMaximize = false,
                CanResize = false,
                Background = BackgroundColor,
            };
            window.OnCloseRequest += () =>
                _closeConfirmed || window.MessageBox("Close Calcium",
                    "Closing this window stops tracking correction until you restart SteamVR.",
                    icon, MessageBoxIcon.Question);
            using var tray = new TrayIcon(window.Hwnd, icon.SmallHandle, GetTrayStatus, Calibrate);

            var layout = new VerticalLayout { Width = BaseLayout.Fill, Height = BaseLayout.Fill, Margin = new Margin(8, 8) };
            window.Children.Add(layout);

            _deviceList = new ListBox
            {
                Width = BaseLayout.Fill,
                Height = BaseLayout.Fill,
                Font = fontMono,
                Foreground = ForegroundColor,
                Background = ElementColor,
            };
            _deviceList.OnSelectedIndexChanged += OnSelectedIndexChanged;
            _deviceList.Items.Add(new($"    Disable Space Correction"));
            layout.Children.Add(_deviceList);

            _helpText = new Label
            {
                Width = BaseLayout.Fill,
                Height = 28,
                Foreground = ForegroundColor,
            };
            layout.Children.Add(_helpText);

            var buttons = new HorizontalLayout { Width = BaseLayout.Fill, Height = 40, Spacing = 8 };
            layout.Children.Add(buttons);

            _calibrateButton = new Button("Calibrate") { Width = 150, Height = 40, Disabled = true };
            _calibrateButton.OnClick += _ => Calibrate();
            buttons.Children.Add(_calibrateButton);

            var (startupOption, startupLabel) = AddCheckbox(buttons, "Minimize on Startup", 160, state.MinimizeOnStartup);
            startupOption.OnCheckedChanged += (_, on) => SetMinimizeOnStartup(on);
            var (trayOption, _) = AddCheckbox(buttons, "Minimize to tray", 130, state.MinimizeToTray);

            void UpdateStartupOption()
            {
                startupOption.Disabled = state.MinimizeToTray;
                startupLabel.Disabled = state.MinimizeToTray;
                startupLabel.Foreground = state.MinimizeToTray ? MutedColor : ForegroundColor;
                NativeBindings.InvalidateRect(startupLabel.Hwnd, 0, true);
            }

            UpdateStartupOption();
            trayOption.OnCheckedChanged += (_, on) =>
            {
                try
                {
                    state.SaveMinimizeToTray(on);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    trayOption.Checked = state.MinimizeToTray;
                    Utilities.Log($"Could not save the tray setting: {ex.Message}");
                    window.MessageBox("Calcium", "Could not save the tray setting.", icon, MessageBoxIcon.Warning, canCancel: false);
                    return;
                }
                UpdateStartupOption();
                tray.SetEnabled(on);
            };

            _versionLabel = new Label("v" + CalciumVersion.Version, Alignment.Right, centerVertically: true)
            {
                Width = BaseLayout.Fill,
                Height = 40,
                Foreground = MutedColor,
                Margin = new Margin(horizontal: 8),
            };
            buttons.Children.Add(_versionLabel);

            var speedLayout = new HorizontalLayout() { Width = BaseLayout.Fill, Height = 40, Spacing = 8 };
            _speedLabel = new Label($"Correction Speed ({State.Current.SpeedFactor:P0}):", centerVertically: true)
            {
                Width = 190,
                Height = 29,
                Foreground = ForegroundColor,
            };
            speedLayout.Children.Add(_speedLabel);
            _speedSlider = new Slider()
            {
                Width = BaseLayout.Fill,
                Height = 40,
                Margin = new Margin(0, 8, 0, -8),
            };
            _speedSlider.OnValueChanged += (_, value) => SetSpeed((int)value);
            speedLayout.Children.Add(_speedSlider);
            layout.Children.Add(speedLayout);

            window.Arrange(); // run layout pass once

            _speedSlider.Min = 1;
            _speedSlider.Max = 200;
            _speedSlider.Value = State.Current.Speed;

            State.Current.OnCalibrationComplete += DispatchDing;
            State.Current.OnCalibrationProgress += ReportCalibrationProgress;

            Application.ScheduleTimer(RefreshDevices, 250);
            RefreshDevices();
            if (state.MinimizeToTray)
                tray.SetEnabled(true);
            else if (state.MinimizeOnStartup)
                window.State = Window.WindowState.Minimized;

            _window = window;
            _windowCreated.Set();
            Utilities.Log("Starting frontend event loop");
            Application.RunEventLoop(); // blocks until the window closes
            State.Current.ActiveTrackerSerial = null; // UI closed: disable tracking
        }
        catch (Exception ex)
        {
            Utilities.Log($"Frontend error: {ex}");
        }
        finally
        {
            State.Current.OnCalibrationComplete -= DispatchDing;
            State.Current.OnCalibrationProgress -= ReportCalibrationProgress;
            _window = null;
            _windowCreated.Set(); // release Dispose even if startup failed
        }
    }

    static (Checkbox Box, Label Label) AddCheckbox(HorizontalLayout row, string text, int labelWidth, bool isChecked)
    {
        var checkbox = new Checkbox
        {
            Width = 20,
            Height = 40,
            Foreground = ForegroundColor,
            Margin = new Margin(6, 0, -4, 0),
        };
        var label = new Label(text, centerVertically: true)
        {
            Width = labelWidth,
            Height = 37,
            Foreground = ForegroundColor,
        };
        row.Children.Add(checkbox);
        row.Children.Add(label);
        checkbox.Checked = isChecked;
        label.OnClick += _ =>
        {
            checkbox.Checked = !checkbox.Checked;
            checkbox.OnCheckedChanged?.Invoke(checkbox, checkbox.Checked);
        };
        return (checkbox, label);
    }

    void RefreshDevices()
    {
        try
        {
            if (_playDing)
            {
                Application.PlaySound(MessageBoxIcon.Information);
                _playDing = false;
            }

            var deviceCount = CollectDevices();
            if (deviceCount < 0)
                return; // failed to collect devices, try again next loop

            var i = 1;
            Device activeDevice = null;
            var activeSerial = State.Current.ActiveTrackerSerial;
            foreach ((var _, var dev) in _deviceSnapshot.AsSpan(0, deviceCount))
            {
                if (!IsSelectableDevice(dev))
                    continue;

                _rowBuffer.Clear();
                BuildDeviceRow(dev, _rowBuffer);
                
                if (_deviceList.Items.Count <= i)
                    _deviceList.Items.Add(new($"{_rowBuffer}"));
                else if (!_deviceList.Items[i].Equals(_rowBuffer))
                    _deviceList.Items[i].Set($"{_rowBuffer}");

                // check if we select this entry
                // if none are found but activeSerial is set we will not select any entry until the stored tracked appears
                if (activeSerial == dev.SerialNumber)
                {
                    activeDevice = dev;
                    _deviceList.SelectedIndex = i;
                }

                i++;
            }

            // not found and not saved, select "Disabled" entry
            if (string.IsNullOrEmpty(activeSerial))
                _deviceList.SelectedIndex = 0;

            for (var j = _deviceList.Items.Count - 1; j >= i; j--)
                _deviceList.Items.Remove(_deviceList.Items[j]);

            UpdateCalibrationDisplay(activeSerial, GetCalibrationStatus(activeSerial, activeDevice));

            // write speed to disk after a delay
            if (_lastSpeedChange.HasValue && (DateTimeOffset.UtcNow - _lastSpeedChange.Value).TotalSeconds > 3)
            {
                State.Current.WriteToDisk();
                _lastSpeedChange = null;
            }

            // debug
            _versionLabel.SetText($"v{CalciumVersion.Version}, {GC.GetTotalAllocatedBytes(precise: false)} B");
        }
        catch (Exception ex)
        {
            Utilities.Log($"An error occurred in the frontend loop: {ex.Message}");
        }
    }

    static bool IsSelectableDevice(Device device) =>
        device?.DeviceClass is OpenVr.DeviceClassController or OpenVr.DeviceClassGenericTracker;

    static CalibrationStatus GetCalibrationStatus(string serial, Device device)
    {
        if (string.IsNullOrEmpty(serial)) return CalibrationStatus.NoTrackerSelected;
        var trackingSpace = State.Current.ActiveTrackingSpace;
        if (device == null || device.IsKnownHandTracking || string.IsNullOrEmpty(trackingSpace) || device.TrackingSpace != trackingSpace)
            return CalibrationStatus.WaitingForTracker;
        if (State.Current.Calibrating) return CalibrationStatus.Calibrating;
        return State.Current.ActiveOffset.Value.IsIdentity ? CalibrationStatus.CalibrationNeeded : CalibrationStatus.Calibrated;
    }

    static CalibrationStatus GetCurrentCalibrationStatus(out string serial)
    {
        serial = State.Current.ActiveTrackerSerial;
        if (!string.IsNullOrEmpty(serial))
            foreach (var (_, device) in State.Current.Devices)
                if (device.SerialNumber == serial && IsSelectableDevice(device))
                    return GetCalibrationStatus(serial, device);

        return GetCalibrationStatus(serial, null);
    }

    static bool CanCalibrate(CalibrationStatus status) =>
        status is CalibrationStatus.CalibrationNeeded or CalibrationStatus.Calibrated;

    (string Text, bool CanCalibrate) GetTrayStatus()
    {
        var status = GetCurrentCalibrationStatus(out _);
        var text = status switch
        {
            CalibrationStatus.NoTrackerSelected => "No tracker selected",
            CalibrationStatus.WaitingForTracker => "Waiting for tracker",
            CalibrationStatus.Calibrating => $"Calibrating {_lastCalibrationProgress * 100:F0}%",
            CalibrationStatus.CalibrationNeeded => "Calibration needed",
            _ => "Calibrated",
        };
        return (text, CanCalibrate(status));
    }

    void UpdateCalibrationDisplay(string serial, CalibrationStatus status)
    {
        _calibrateButton.Disabled = !CanCalibrate(status);
        switch (status)
        {
            case CalibrationStatus.NoTrackerSelected:
                _helpText.SetText($"Select the device that you have attached to your headset in the list above. 🔍");
                break;
            case CalibrationStatus.WaitingForTracker:
                _helpText.SetText($"Waiting on tracker saved by serial number ({serial}). Make sure it's tracking! ⌛");
                break;
            case CalibrationStatus.Calibrating:
                _helpText.SetText($"Calibration progress: {_lastCalibrationProgress:P1} Slowly move your head along all axes! 🔃");
                break;
            case CalibrationStatus.CalibrationNeeded:
                _helpText.SetText($"Click 'Calibrate' and follow the instructions to perform the one-time setup. ⚙️");
                break;
            case CalibrationStatus.Calibrated:
                _helpText.SetText($"Calibration found for {serial}. Everything should be working! ✔️");
                break;
        }
    }

    int CollectDevices()
    {
        var deviceCount = State.Current.Devices.Count;
        if (_deviceSnapshot.Length < deviceCount)
            _deviceSnapshot = new KeyValuePair<uint, Device>[deviceCount];
        else
            Array.Clear(_deviceSnapshot);

        try
        {
            // zero-alloc snapshotting of the concurrent dictionary
            ((ICollection<KeyValuePair<uint, Device>>)State.Current.Devices).CopyTo(_deviceSnapshot, 0);
        }
        catch (ArgumentException)
        {
            // device change mid-copy
            return -1;
        }

        // CopyTo can fill fewer slots if devices disconnect after Count was read.
        while (deviceCount > 0 && _deviceSnapshot[deviceCount - 1].Value == null) deviceCount--;

        // alloc-free basic insertion sort
        int i, j;
        for (i = 1; i < deviceCount; i++)
        {
            var cmp = _deviceSnapshot[i];
            for (j = i - 1; j >= 0 && _deviceSnapshot[j].Key > cmp.Key; j--)
                _deviceSnapshot[j + 1] = _deviceSnapshot[j];
            _deviceSnapshot[j + 1] = cmp;
        }

        return _deviceSnapshotCount = deviceCount;
    }

    static void BuildDeviceRow(Device d, TextBuffer b)
    {
        if (d.ID >= 10) b.Append($"{d.ID}  ");
        else b.Append($" {d.ID}  ");
        AppendField(b, d.SerialNumber, 12);
        AppendField(b, ClassToString(d.DeviceClass, d.IsKnownHandTracking), 7);
        AppendField(b, d.TrackingSpace, 10, padding: 1);
        AppendLastPosition(b, d);

        if (!d.IsKnownHandTracking)
        {
            b.Append($"  ");
            AppendOutlierState(b, d);
        }

        static void AppendField(TextBuffer b, string text, int width, int padding = 2)
        {
            var length = Math.Min(text.Length, width);
            b.Append($"{text.AsSpan(0, length)}");
            for (var pad = width - length + padding; pad > 0; pad--)
                b.Append($" ");
        }

        static void AppendOutlierState(TextBuffer b, Device d)
        {
            switch (d.Outliers.LastState)
            {
                case Outliers.State.Init: b.Append($"Init"); break;
                case Outliers.State.Drift: b.Append($"Drift"); break;
                case Outliers.State.Invalid: b.Append($"Invalid"); break;
                case Outliers.State.Valid: b.Append($"Valid!"); break;
                case Outliers.State.OutlierTranslation: b.Append($"Transl."); break;
                case Outliers.State.OutlierRotation: b.Append($"Rotate"); break;
                case Outliers.State.Recovering: b.Append($"Recover"); break;
                case Outliers.State.LostTracking: b.Append($"Lost T."); break;
                default: b.Append($"Unknown"); break;
            }
        }

        static void AppendLastPosition(TextBuffer b, Device d)
        {
            var v = d.LastPose.Value;
            if (v.IsIdentity)
            {
                b.Append($" N/A");
                return;
            }

            var pos = v.Translation;
            if (pos.X < 0) b.Append($"{pos.X:F1}");
            else b.Append($" {pos.X:F1}");
            if (pos.Y < 0) b.Append($" {pos.Y:F1}");
            else b.Append($"  {pos.Y:F1}");
            if (pos.Z < 0) b.Append($" {pos.Z:F1}");
            else b.Append($"  {pos.Z:F1}");
        }

        static string ClassToString(int deviceClass, bool isHand) => deviceClass switch
        {
            OpenVr.DeviceClassController => isHand ? "Hand" : "Control",
            OpenVr.DeviceClassGenericTracker => "Tracker",
            _ => deviceClass.ToString(),
        };
    }

    private void OnSelectedIndexChanged(ListBox _, int index)
    {
        if (index == 0)
        {
            State.Current.ActiveTrackerSerial = null; // disabled
            return;
        }
        
        var iter = 1;
        foreach (var (_, dev) in _deviceSnapshot.AsSpan(0, _deviceSnapshotCount))
        {
            if (!IsSelectableDevice(dev))
                continue;

            if (iter == index)
            {
                State.Current.ActiveTrackerSerial = dev.SerialNumber;
                return;
            }

            if (++iter > index)
                break;
        }
    }

    void ReportCalibrationProgress(float progress) => _lastCalibrationProgress = progress;
    void DispatchDing() => _playDing = true;

    void Calibrate()
    {
        if (!CanCalibrate(GetCurrentCalibrationStatus(out var serial))) return;
        _lastCalibrationProgress = 0;
        State.Current.Calibrating = true;
        UpdateCalibrationDisplay(serial, CalibrationStatus.Calibrating);
    }
    static void SetMinimizeOnStartup(bool minimize)
    {
        State.Current.MinimizeOnStartup = minimize;
        State.Current.WriteToDisk();
    }
    void SetSpeed(int speed)
    {
        State.Current.Speed = speed;
        _lastSpeedChange = DateTimeOffset.UtcNow;
        _speedLabel.SetText($"Correction Speed ({State.Current.SpeedFactor:P0}):");
    }

    public void Dispose()
    {
        _windowCreated.Wait();
        _closeConfirmed = true; // driver unload: close without confirmation
        if (_window is Window window)
            window.Dispose(); // thread-safe: posts WM_CLOSE
        _thread?.Join();
    }
}
