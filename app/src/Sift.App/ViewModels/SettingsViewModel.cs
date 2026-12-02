using CommunityToolkit.Mvvm.ComponentModel;
using Sift.App.Models;
using Sift.App.Protocol;

namespace Sift.App.ViewModels;

/// <summary>State of the settings dialog (cache + search threads), with usage numbers from the engine's status.</summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        Load(main.Cache);
    }

    public int MaxWorkers => CacheSettings.MaxWorkers;
    public string AutoWorkersLabel => $"Auto ({Environment.ProcessorCount} cores)";

    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private bool _preload = true;
    [ObservableProperty] private bool _persist = true;
    [ObservableProperty] private decimal _memoryMb = 2048;
    [ObservableProperty] private decimal _diskMb = 1024;
    [ObservableProperty] private decimal _level = 3;
    [ObservableProperty] private decimal _workers;
    [ObservableProperty] private string _cacheDir = "";
    [ObservableProperty] private string _usage = "";
    [ObservableProperty] private bool _busy;

    public bool MemoryEnabled => Enabled;
    public bool DiskEnabled => Enabled && Persist;

    partial void OnEnabledChanged(bool value) { OnPropertyChanged(nameof(MemoryEnabled)); OnPropertyChanged(nameof(DiskEnabled)); }
    partial void OnPersistChanged(bool value) => OnPropertyChanged(nameof(DiskEnabled));

    public void Load(CacheSettings c)
    {
        Enabled = c.Enabled;
        Preload = c.Preload;
        Persist = c.Persist;
        MemoryMb = c.MemoryMb;
        DiskMb = c.DiskMb;
        Level = c.Level;
        Workers = c.Workers;
        CacheDir = c.CacheDir ?? "";
    }

    /// <summary>The edited values, clamped into their valid ranges.</summary>
    public CacheSettings ToSettings() => SettingsStore.Normalize(_main.Cache with
    {
        Enabled = Enabled, Preload = Preload, Persist = Persist,
        MemoryMb = (int)Math.Clamp(MemoryMb, 0, int.MaxValue), DiskMb = (int)Math.Clamp(DiskMb, 0, int.MaxValue),
        Level = (int)Math.Clamp(Level, 0, 100), Workers = (int)Math.Clamp(Workers, 0, 100000),
        CacheDir = CacheDir,
    });

    public void ResetCacheDir() => CacheDir = "";

    public async Task RefreshUsageAsync()
    {
        try
        {
            var ev = await _main.RequestStatusAsync().WaitAsync(TimeSpan.FromSeconds(3));
            if (ev is StatusEvent s)
                Usage = $"In use: {Formatting.Size(s.MemoryBytes)} in memory ({Formatting.N(s.Files)} files) · {Formatting.Size(s.DiskUsageBytes)} on disk";
            else Usage = "";
        }
        catch (Exception e) when (e is TimeoutException or ObjectDisposedException or IOException
                                      or Engine.EngineNotFoundException)
        {
            Usage = "In use: unavailable (engine not running)";
        }
    }

    public async Task ClearDiskCacheAsync()
    {
        Busy = true;
        try
        {
            await _main.ClearCacheAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception e) when (e is TimeoutException or IOException or ObjectDisposedException) { }
        finally { Busy = false; }
        await RefreshUsageAsync();
    }

    public void Apply() => _main.ApplyCacheSettings(ToSettings());
}
