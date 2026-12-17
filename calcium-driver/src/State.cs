using System.Collections.Concurrent;
using System.Numerics;

public class State
{
    public static State Current { get; } = new State();
    public readonly PoseHandler PoseHandler = new();

    public volatile string ActiveTrackerSerial = null; // serial number of the tracker mounted to the HMD, selected by user

    // calibration state and start/end logic
    private volatile int _calibrating = 0;
    public bool Calibrating
    {
        get => _calibrating != 0;
        set
        {
            if (value)
            {
                if (Interlocked.CompareExchange(ref _calibrating, 1, 0) == 0)
                {
                    ActiveOffset.Set(Matrix4x4.Identity);
                    ActiveCorrection.Set(Matrix4x4.Identity);
                    Utilities.Log("Calibration started.");
                }
            }
            else
            {
                if (Interlocked.CompareExchange(ref _calibrating, 0, 1) == 1)
                {
                    OnCalibrationComplete?.Invoke();
                    Utilities.Log("Calibration finished.");
                }
            }
        }
    }

    // calibration events and progress reporting
    public event Action OnCalibrationComplete;
    public event Action<float> OnCalibrationProgress;
    public void ReportCalibrationProgress(float progress) => OnCalibrationProgress?.Invoke(progress);

    // user preferences
    public volatile int Speed = 100; // default speed value (0-200)
    public float SpeedFactor => Speed / 100f;
    public volatile bool CalibrateScale = false;
    public bool MinimizeOnStartup = false;
    public bool MinimizeToTray { get; private set; }
    readonly Lock _settingsGate = new();

    // connected devices and their properties
    public readonly ConcurrentDictionary<uint, Device> Devices = new();
    public volatile string ActiveTrackingSpace = null; // cache of TrackingSpace matching ActiveSerialNumber, set and used by

    // active matrices
    public PooledAtomicStrongBox<Matrix4x4> ActiveOffset = new(32, Matrix4x4.Identity); // offset of the rigidly mounted tracker from HMD pivot
    public PooledAtomicStrongBox<Matrix4x4> ActiveCorrection = new(32, Matrix4x4.Identity); // active world-space correction matrix
    public volatile bool GravityAligned = false; // true if "up" is driver-constrained to gravity allowing Yaw-only correction

    public void InsertDevice(uint id)
    {
        var ct = DeviceProperties.GetContainer(id);
        var trackingSpace = DeviceProperties.GetString(ct, id, OpenVr.PropTrackingSystemName);
        var serialNumber = DeviceProperties.GetString(ct, id, OpenVr.PropSerialNumber);
        var deviceClass = DeviceProperties.GetInt(ct, id, OpenVr.PropDeviceClass);
        if (Devices.TryAdd(id, new Device(id, trackingSpace, serialNumber, deviceClass)))
            Utilities.Log($"Added device: ID={id}, TrackingSpace={trackingSpace}, SerialNumber={serialNumber}, DeviceClass={deviceClass}");
    }

    public void RemoveDevice(uint id)
    {
        if (Devices.TryRemove(id, out _))
            Utilities.Log("Device disconnected: " + id);
    }

    public void WriteToDisk()
    {
        lock (_settingsGate)
        {
            var offset = ActiveOffset.Value;
            var path = Path.Combine(Utilities.GetDataPath(), "settings.ini");
            var ini =
                $"TargetSerialNumber = {ActiveTrackerSerial ?? ""}{Environment.NewLine}" +
                $"ActiveOffset = {Utilities.SerializeMatrix(offset)}{Environment.NewLine}" +
                $"GravityAligned = {GravityAligned}{Environment.NewLine}" +
                $"MinimizeOnStartup = {MinimizeOnStartup}{Environment.NewLine}" +
                $"Speed = {Speed}{Environment.NewLine}" +
                $"CalibrateScale = {CalibrateScale}{Environment.NewLine}" +
                $"MinimizeToTray = {MinimizeToTray}";
            WriteSettingsFile(path, ini);
            Utilities.Log($"Wrote settings to disk at {path}");
        }
    }

    public void SaveMinimizeToTray(bool enabled)
    {
        lock (_settingsGate)
        {
            var path = Path.Combine(Utilities.GetDataPath(), "settings.ini");
            // Toggling the tray during calibration should preserve the last saved offset.
            var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
            var index = lines.FindLastIndex(line => line.Split('=', 2)[0].Trim() == nameof(MinimizeToTray));
            var setting = $"MinimizeToTray = {enabled}";
            if (index >= 0) lines[index] = setting;
            else lines.Add(setting);
            WriteSettingsFile(path, string.Join(Environment.NewLine, lines));
            MinimizeToTray = enabled;
        }
    }

    static void WriteSettingsFile(string path, string contents)
    {
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void ReadFromDisk()
    {
        MinimizeToTray = false;
        var path = Path.Combine(Utilities.GetDataPath(), "settings.ini");
        try
        {
            Utilities.Log($"Reading settings from disk at {path}:");
            var ini = File.ReadAllText(path);
            var lines = ini.Split([Environment.NewLine], StringSplitOptions.None);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split("=", 2);
                if (parts.Length != 2) continue;
                var key = parts[0].Trim();
                var value = parts[1].Trim();
                if (key == "TargetSerialNumber") ActiveTrackerSerial = value;
                if (key == "ActiveOffset") ActiveOffset.Set(Utilities.DeserializeMatrix(value).GetValueOrDefault(Matrix4x4.Identity));
                if (key == "GravityAligned") GravityAligned = bool.Parse(value);
                if (key == "MinimizeOnStartup") MinimizeOnStartup = bool.Parse(value);
                if (key == nameof(MinimizeToTray) && bool.TryParse(value, out var tray)) MinimizeToTray = tray;
                if (key == "Speed") Speed = int.Parse(value);
                if (key == "CalibrateScale") CalibrateScale = bool.Parse(value);

                Utilities.Log($" - {key} = {value}");
            }
            Utilities.Log($"Read settings from disk from {path}");

            if (Matrix4x4.Decompose(ActiveOffset.Value, out var scale, out var rotation, out var translation))
                Utilities.Log($"Loaded - Scale: {scale}, Rotation: {Utilities.EulerAngles(rotation)}, Translation: {translation}");
        }
        catch (Exception ex)
        {
            Utilities.Log($"Failed to read settings from disk: {ex}");
        }
    }
}

public class Device(uint id, string trackingSpace, string serialNumber, int deviceClass)
{
    public uint ID { get; } = id;

    public readonly Lock PoseGate = new(); // Used externally in PoseHook to prevent re-entrance on the same id, uncontended in regular flow

    public readonly Outliers Outliers = new();
    public PooledAtomicStrongBox<Matrix4x4> LastPose { get; } = new(16, Matrix4x4.Identity);

    public volatile string TrackingSpace = trackingSpace;
    public volatile string SerialNumber = serialNumber;
    public volatile int DeviceClass = deviceClass;

    // TODO: Add more devices here
    public bool IsKnownHandTracking => SerialNumber.StartsWith("VRLINKQ_Hand") || SerialNumber == "HANDL" || SerialNumber == "HANDR";
}
