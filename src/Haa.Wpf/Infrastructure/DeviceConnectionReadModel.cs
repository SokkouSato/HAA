using System.ComponentModel;
using Haa.Core.Config;
using Haa.Core.Maa;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Infrastructure;

/// <summary>
/// Read-only projection over the active device connection settings for isolated toolbox tools.
/// </summary>
public interface IDeviceConnectionReadModel
{
    string AdbPath { get; }
    string Address { get; }
    string DisplayAddress { get; }
    string PresetName { get; }
    string ResourceName { get; }
    string DisplaySummary { get; }
    bool IsConfigured { get; }
    int ConnectTimeoutSeconds { get; }

    event Action? ConnectionChanged;

    DeviceConnectionSnapshot GetSnapshot();
}

/// <summary>
/// Wraps <see cref="ConnectionViewModel"/> as a strictly read-only projection with no mutable setters,
/// forwarding relevant property changes as <see cref="ConnectionChanged"/> notifications.
/// </summary>
public sealed class DeviceConnectionReadModel : IDeviceConnectionReadModel, IDisposable
{
    private static readonly HashSet<string> WatchedProperties = new(StringComparer.Ordinal)
    {
        nameof(ConnectionViewModel.AdbPath),
        nameof(ConnectionViewModel.Address),
        nameof(ConnectionViewModel.DisplayAddress),
        nameof(ConnectionViewModel.EmulatorPath),
        nameof(ConnectionViewModel.PresetName),
        nameof(ConnectionViewModel.ResourceName),
        nameof(ConnectionViewModel.LdExtrasEnabled),
        nameof(ConnectionViewModel.LdInstallDir),
        nameof(ConnectionViewModel.LdIndex),
        nameof(ConnectionViewModel.MumuExtrasEnabled),
        nameof(ConnectionViewModel.MumuInstallDir),
        nameof(ConnectionViewModel.MumuIndex),
        nameof(ConnectionViewModel.AvdExtrasEnabled),
        nameof(ConnectionViewModel.ModAvdExtrasEnabled),
        nameof(ConnectionViewModel.ModAvdInstallDir),
        nameof(ConnectionViewModel.AndrowsExtrasEnabled),
        nameof(ConnectionViewModel.TouchMode),
        nameof(ConnectionViewModel.ConnectTimeoutSeconds),
    };

    private readonly ConnectionViewModel _connection;
    private readonly Func<ConnectionConfig?>? _configProvider;
    private int _disposed;

    public DeviceConnectionReadModel(
        ConnectionViewModel connection,
        Func<ConnectionConfig?>? configProvider = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _configProvider = configProvider;
        _connection.PropertyChanged += OnConnectionPropertyChanged;
    }

    public string AdbPath => _connection.AdbPath;
    public string Address => _connection.Address;
    public string DisplayAddress => _connection.DisplayAddress;
    public string PresetName => _connection.PresetName;
    public string ResourceName => _connection.ResourceName;
    public int ConnectTimeoutSeconds => _connection.ConnectTimeoutSeconds;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(AdbPath) && !string.IsNullOrWhiteSpace(Address);

    public string DisplaySummary
    {
        get
        {
            var addr = (Address ?? "").Trim();
            if (string.IsNullOrWhiteSpace(addr))
                return "未配置设备";

            var preset = (PresetName ?? "").Trim();
            return string.IsNullOrWhiteSpace(preset) ? addr : $"{preset} - {addr}";
        }
    }

    public event Action? ConnectionChanged;

    public DeviceConnectionSnapshot GetSnapshot()
    {
        var rawCfg = _configProvider?.Invoke();
        return new DeviceConnectionSnapshot(
            AdbPath: (_connection.AdbPath ?? "").Trim(),
            Address: (_connection.Address ?? "").Trim(),
            EmulatorPath: (_connection.EmulatorPath ?? "").Trim(),
            PresetName: string.IsNullOrWhiteSpace(_connection.PresetName) ? "Auto" : _connection.PresetName.Trim(),
            LdExtrasEnabled: _connection.LdExtrasEnabled,
            LdInstallDir: (_connection.LdInstallDir ?? "").Trim(),
            LdIndex: Math.Max(0, _connection.LdIndex),
            MumuExtrasEnabled: _connection.MumuExtrasEnabled,
            MumuInstallDir: (_connection.MumuInstallDir ?? "").Trim(),
            MumuIndex: Math.Max(0, _connection.MumuIndex),
            AvdExtrasEnabled: _connection.AvdExtrasEnabled,
            ModAvdExtrasEnabled: _connection.ModAvdExtrasEnabled,
            ModAvdInstallDir: (_connection.ModAvdInstallDir ?? "").Trim(),
            AndrowsExtrasEnabled: _connection.AndrowsExtrasEnabled,
            TouchMode: string.IsNullOrWhiteSpace(_connection.TouchMode) ? "Auto" : _connection.TouchMode.Trim(),
            ScreencapMethod: rawCfg?.ScreencapMethod ?? 0UL,
            InputMethod: rawCfg?.InputMethod ?? 0UL,
            ConnectTimeoutSeconds: _connection.ConnectTimeoutSeconds);
    }

    private void OnConnectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (string.IsNullOrEmpty(e.PropertyName) || WatchedProperties.Contains(e.PropertyName))
            ConnectionChanged?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _connection.PropertyChanged -= OnConnectionPropertyChanged;
        ConnectionChanged = null;
    }
}
