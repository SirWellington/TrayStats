using CommunityToolkit.Mvvm.ComponentModel;

namespace TrayStats.Models;

public partial class CpuCoreData : ObservableObject
{
    [ObservableProperty] private int _coreIndex;
    [ObservableProperty] private float _usage;
    [ObservableProperty] private float _temperature;
    [ObservableProperty] private float _clock;
    [ObservableProperty] private bool _isParked;
    [ObservableProperty] private bool _isPCore = true;
}

public partial class CpuData : ObservableObject
{
    [ObservableProperty] private float _totalLoad;
    [ObservableProperty] private float _temperature;
    [ObservableProperty] private float _packagePower;
    [ObservableProperty] private float _clock;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private int _coreCount;
    [ObservableProperty] private int _threadCount;

    /// <summary>
    /// True when no CPU temperature sensor reports a value and package power is
    /// zero, which is the state of a system without the PawnIO driver installed
    /// (this build of LibreHardwareMonitorLib reads MSRs through it).
    /// </summary>
    [ObservableProperty] private bool _needsPawnIo;

    public List<CpuCoreData> Cores { get; set; } = new();
}
