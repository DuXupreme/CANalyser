using System.Collections.ObjectModel;
using CanAnalyzer.App.Models;
using CanAnalyzer.App.Services;
using CanAnalyzer.App.State;
using CanAnalyzer.Core.Domain;
using CanAnalyzer.Core.Utilities;
using CanAnalyzer.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanAnalyzer.App.ViewModels;

/// <summary>
/// Settings/diagnostics tab view model.
/// </summary>
public sealed partial class SettingsDiagnosticsViewModel : ObservableObject
{
    private readonly IUpdateService _updateService;
    private readonly IMessageDialogService _messageDialogService;
    private readonly ITelemetryService _telemetryService;
    private Func<Task>? _applySettingsAsync;
    private Func<bool, Task>? _closeAndClearAsync;
    private Func<bool, bool>? _canCloseAndClear;
    private readonly OnlineDownloadCache _downloadCache;

    [ObservableProperty]
    private string _onlineCacheStatus = "Opslag wordt berekend...";

    [ObservableProperty]
    private bool _isCacheBusy;

    [ObservableProperty]
    private string _analysisCacheStatus = "Opslag wordt berekend...";

    [ObservableProperty]
    private string _totalCacheStatus = "Totale cacheopslag wordt berekend...";

    [ObservableProperty]
    private string _analysisCleanupStatus = string.Empty;

    public string DownloadCacheDirectory { get; }
    public string FrameCacheDirectory { get; }
    public string SampleCacheDirectory { get; }
    public string ConversionCacheDirectory { get; }

    public IAsyncRelayCommand RefreshOnlineCacheCommand { get; }
    public IAsyncRelayCommand ClearOnlineCacheCommand { get; }
    public IAsyncRelayCommand ClearUnusedAnalysisCacheCommand { get; }
    public IAsyncRelayCommand CloseDatasetAndClearAnalysisCacheCommand { get; }
    public IAsyncRelayCommand ClearAllCacheCommand { get; }

    [ObservableProperty]
    private string? _logFilePath;

    [ObservableProperty]
    private string? _dbcFilePath;

    [ObservableProperty]
    private string _lastOperationSummary = "Nog geen verwerking uitgevoerd.";

    [ObservableProperty]
    private string _decodeDiagnostics = string.Empty;

    [ObservableProperty]
    private string _integritySummary = "Nog geen dataset geladen.";

    [ObservableProperty]
    private string _currentMeasurementSummary = "Geen meting geopend.";

    [ObservableProperty]
    private string _currentSourceLogPath = string.Empty;

    [ObservableProperty]
    private string _currentSourceDbcPath = string.Empty;

    public ObservableCollection<DatasetSourceRow> CurrentSourceFiles { get; } = [];

    [ObservableProperty]
    private string _lastErrorDetails = string.Empty;

    [ObservableProperty]
    private string _settingsFilePath = string.Empty;

    public DisplayLimits DisplayLimits { get; }

    public int DefaultMaxPointsPerTrace
    {
        get => DisplayLimits.MaxPointsPerTrace;
        set => DisplayLimits.MaxPointsPerTrace = value;
    }

    [ObservableProperty]
    private int _defaultSubplotHeight = 280;

    public bool DefaultUseDownsampling
    {
        get => DisplayLimits.UseDownsampling;
        set => DisplayLimits.UseDownsampling = value;
    }

    [ObservableProperty]
    private bool _defaultShowLegend = true;

    [ObservableProperty]
    private bool _defaultLinkXAxisAcrossPanels = true;

    public int DefaultRawMaxRows
    {
        get => DisplayLimits.RawRowsPerPage;
        set => DisplayLimits.RawRowsPerPage = value;
    }

    [ObservableProperty]
    private string _settingsSaveStatus = string.Empty;

    [ObservableProperty]
    private string _updateStatus = string.Empty;

    [ObservableProperty]
    private bool _telemetryEnabled = true;

    [ObservableProperty]
    private string _telemetryEndpointUrl = string.Empty;

    [ObservableProperty]
    private string _telemetryEndpointKey = string.Empty;

    [ObservableProperty]
    private string _telemetryInstallationId = string.Empty;

    [ObservableProperty]
    private string _telemetryLocalLogPath = string.Empty;

    [ObservableProperty]
    private int _telemetryRetentionDays = 180;

    public SettingsDiagnosticsViewModel(
        IUpdateService updateService,
        IMessageDialogService messageDialogService,
        ITelemetryService telemetryService,
        DisplayLimits displayLimits,
        string? analysisCacheDirectory = null,
        string? downloadCacheDirectory = null)
    {
        analysisCacheDirectory ??= AnalysisCacheStorage.DefaultDirectory;
        FrameCacheDirectory = System.IO.Path.Combine(analysisCacheDirectory, "frame-cache");
        SampleCacheDirectory = System.IO.Path.Combine(analysisCacheDirectory, "sample-cache");
        ConversionCacheDirectory = System.IO.Path.Combine(analysisCacheDirectory, "mf4-import");
        DownloadCacheDirectory = downloadCacheDirectory ?? OnlineDownloadCache.DefaultDirectory;
        _downloadCache = new(DownloadCacheDirectory);
        _updateService = updateService;
        _messageDialogService = messageDialogService;
        _telemetryService = telemetryService;
        DisplayLimits = displayLimits;
        DisplayLimits.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(DisplayLimits.MaxPointsPerTrace): OnPropertyChanged(nameof(DefaultMaxPointsPerTrace)); break;
                case nameof(DisplayLimits.UseDownsampling): OnPropertyChanged(nameof(DefaultUseDownsampling)); break;
                case nameof(DisplayLimits.RawRowsPerPage): OnPropertyChanged(nameof(DefaultRawMaxRows)); break;
            }
        };
        TelemetryLocalLogPath = _telemetryService.LocalLogPath;
        ApplyProgramSettingsCommand = new AsyncRelayCommand(ApplyProgramSettingsAsync);
        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
        RefreshOnlineCacheCommand = new AsyncRelayCommand(() => UpdateOnlineCacheAsync(false), () => !IsCacheBusy);
        ClearOnlineCacheCommand = new AsyncRelayCommand(() => UpdateOnlineCacheAsync(true), () => !IsCacheBusy);
        ClearUnusedAnalysisCacheCommand = new AsyncRelayCommand(() => RunCleanupAsync(closeDataset: false), () => !IsCacheBusy);
        CloseDatasetAndClearAnalysisCacheCommand = new AsyncRelayCommand(() => RunCleanupAsync(closeDataset: true),
            () => !IsCacheBusy && _canCloseAndClear?.Invoke(false) == true);
        ClearAllCacheCommand = new AsyncRelayCommand(() => RunCleanupAsync(closeDataset: true, all: true),
            () => !IsCacheBusy && _canCloseAndClear?.Invoke(true) == true);
    }

    internal void BindAnalysisStorageHandlers(Func<bool, Task> closeAndClearAsync, Func<bool, bool> canCloseAndClear)
    {
        _closeAndClearAsync = closeAndClearAsync;
        _canCloseAndClear = canCloseAndClear;
        NotifyStorageStateChanged();
    }

    public void NotifyStorageStateChanged()
    {
        RefreshOnlineCacheCommand.NotifyCanExecuteChanged();
        ClearOnlineCacheCommand.NotifyCanExecuteChanged();
        ClearUnusedAnalysisCacheCommand.NotifyCanExecuteChanged();
        CloseDatasetAndClearAnalysisCacheCommand.NotifyCanExecuteChanged();
        ClearAllCacheCommand.NotifyCanExecuteChanged();
    }

    private async Task RunCleanupAsync(bool closeDataset, bool all = false)
    {
        if (IsCacheBusy) return;
        if (closeDataset && (_canCloseAndClear?.Invoke(all) != true || _closeAndClearAsync is null)) return;
        if (all && !_messageDialogService.Confirm("Alle cache wissen?",
            "CANalyser stopt lopende analyses en sluit de huidige dataset. Alle lokale downloads, tijdelijke conversies " +
            "en herkende analysebestanden van huidige en oudere versies worden gewist.\n\n" +
            "Bronlogs, databases, instellingen, profielen, exports en logs op AWS blijven behouden. " +
            "Voor online logs moet je opnieuw downloaden.\n\nWil je doorgaan?")) return;
        IsCacheBusy = true;
        NotifyStorageStateChanged();
        try
        {
            AnalysisCleanupStatus = all ? "Lokale cache opruimen..." : "Ongebruikte analyseopslag opruimen...";
            if (closeDataset) await _closeAndClearAsync!(all);
            else await ClearStorageAsync(all: false);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AnalysisCleanupStatus = $"Opruimen niet voltooid. {ex.Message}";
        }
        finally
        {
            IsCacheBusy = false;
            NotifyStorageStateChanged();
        }
        await UpdateOnlineCacheAsync(false);
    }

    internal async Task ClearStorageAsync(bool all, Func<Task>? closeDataset = null, ICollection<string>? removedDownloads = null)
    {
        string[] roots = [FrameCacheDirectory, SampleCacheDirectory, ConversionCacheDirectory];
        // Disposing the current dataset also deletes files. Count those before its last reader exits.
        var before = closeDataset is null ? 0 : await Task.Run(() =>
            roots.Sum(root => AnalysisCacheStorage.Inspect(root, recursive: true).Bytes));
        if (closeDataset is not null) await closeDataset();
        var results = await Task.Run(() => roots.Select(root =>
            all ? AnalysisCacheStorage.ClearAll(root) : AnalysisCacheStorage.ClearUnused(root)).ToArray());
        var downloads = all ? await Task.Run(() => _downloadCache.Clear(removedPaths: removedDownloads)) : null;
        var deleted = closeDataset is null ? results.Sum(result => result.Usage.DeletedBytes)
            : Math.Max(0, before - results.Sum(result => result.Usage.Bytes));
        var active = results.Sum(result => result.BusySessions);
        var unowned = results.Sum(result => result.UnownedEntries);
        var rejected = results.Sum(result => result.RejectedSessions);
        AnalysisCleanupStatus = $"{FormatCacheSize(deleted + (downloads?.DeletedBytes ?? 0))} vrijgemaakt.";
        if (active > 0) AnalysisCleanupStatus += $" {active:N0} actieve of vergrendelde analysesessies behouden.";
        if (downloads is { Files: > 0 }) AnalysisCleanupStatus += $" {downloads.Files:N0} downloads konden niet worden gewist.";
        if (unowned > 0) AnalysisCleanupStatus += all
            ? $" {unowned:N0} onbekende items behouden."
            : $" {unowned:N0} oude of onbekende items behouden. Kies ‘Alle cache wissen’ voor oude cachebestanden.";
        if (rejected > 0) AnalysisCleanupStatus += $" {rejected:N0} sessies met bestandsverwijzingen overgeslagen.";
    }

    private async Task UpdateOnlineCacheAsync(bool clear)
    {
        IsCacheBusy = true;
        NotifyStorageStateChanged();
        var preserve = string.IsNullOrEmpty(CurrentSourceLogPath) ? LogFilePath : CurrentSourceLogPath;
        try
        {
            OnlineCacheStatus = clear ? "Downloadcache opruimen..." : "Opslag berekenen...";
            AnalysisCacheStatus = "Analyseopslag berekenen...";
            TotalCacheStatus = "Totale cacheopslag wordt berekend...";
            var (usage, frames, samples, conversion) = await Task.Run(() => (
                clear ? _downloadCache.Clear(preserve) : _downloadCache.Inspect(),
                AnalysisCacheStorage.Inspect(FrameCacheDirectory, recursive: true),
                AnalysisCacheStorage.Inspect(SampleCacheDirectory, recursive: true),
                AnalysisCacheStorage.Inspect(ConversionCacheDirectory, recursive: true)));
            AnalysisCacheStatus = $"Frame-cache: {FormatUsage(frames)}\n" +
                                  $"Gedecodeerde data: {FormatUsage(samples)}\n" +
                                  $"Tijdelijke conversie: {FormatUsage(conversion)}";
            TotalCacheStatus = $"Lokale cache: {FormatCacheSize(usage.Bytes + frames.Bytes + samples.Bytes + conversion.Bytes)}";
            OnlineCacheStatus = $"Downloads: {FormatUsage(usage)}";
            if (clear) AnalysisCleanupStatus = $"{FormatCacheSize(usage.DeletedBytes)} vrijgemaakt. Actieve of vergrendelde bestanden blijven bewaard.";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            OnlineCacheStatus = $"Cache kon niet volledig worden verwerkt: {ex.Message}";
            AnalysisCacheStatus = "Analyseopslag kon niet volledig worden bepaald.";
            TotalCacheStatus = "Totale cacheopslag onbekend; vernieuw om opnieuw te proberen.";
        }
        finally
        {
            IsCacheBusy = false;
            NotifyStorageStateChanged();
        }
    }

    private static string FormatUsage(CacheUsage usage) =>
        $"{FormatCacheSize(usage.Bytes)} ({usage.Files:N0} {(usage.Files == 1 ? "bestand" : "bestanden")})";

    private static string FormatCacheSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):N2} GB",
        >= 1024 * 1024 => $"{bytes / (1024d * 1024):N1} MB",
        >= 1024 => $"{bytes / 1024d:N1} kB",
        _ => $"{bytes:N0} B"
    };

    /// <summary>Versie van de draaiende app, voor weergave.</summary>
    public string AppVersion => _updateService.CurrentVersion;

    public ObservableCollection<string> RecentLogFiles { get; } = [];

    public ObservableCollection<string> RecentDbcFiles { get; } = [];

    public ObservableCollection<MessageSummary> MessageSummaries { get; } = [];

    public IAsyncRelayCommand ApplyProgramSettingsCommand { get; }

    public IAsyncRelayCommand CheckForUpdatesCommand { get; }

    public void BindApplySettingsHandler(Func<Task> applySettingsAsync)
    {
        _applySettingsAsync = applySettingsAsync;
    }

    public void ApplySettings(AppSettings settings, string settingsPath)
    {
        MachineExportDirectory = settings.MachineExportDirectory ?? string.Empty;
        MachineExportIncludeSamples = settings.MachineExportIncludeSamples;
        LogFilePath = settings.LastLogFilePath;
        DbcFilePath = settings.LastDbcFilePath;
        SettingsFilePath = settingsPath;

        RecentLogFiles.Clear();
        foreach (var item in settings.RecentLogFiles)
        {
            RecentLogFiles.Add(item);
        }

        RecentDbcFiles.Clear();
        foreach (var item in settings.RecentDbcFiles)
        {
            RecentDbcFiles.Add(item);
        }

        DefaultMaxPointsPerTrace = settings.LastPlotViewOptions.MaxPointsPerTrace;
        DefaultSubplotHeight = settings.LastPlotViewOptions.SubplotHeight;
        DefaultUseDownsampling = settings.LastPlotViewOptions.UseDownsampling;
        DefaultShowLegend = settings.LastPlotViewOptions.ShowLegend;
        DefaultLinkXAxisAcrossPanels = settings.LastPlotViewOptions.LinkXAxisAcrossPanels;
        DefaultRawMaxRows = settings.LastRawFrameFilter.MaxRows <= 0 ? 50_000 : settings.LastRawFrameFilter.MaxRows;
        TelemetryEnabled = settings.Telemetry.Enabled;
        TelemetryEndpointUrl = settings.Telemetry.EndpointUrl;
        TelemetryEndpointKey = settings.Telemetry.EndpointKey;
        TelemetryInstallationId = settings.Telemetry.InstallationId;
        TelemetryLocalLogPath = _telemetryService.LocalLogPath;
        TelemetryRetentionDays = Math.Clamp(settings.Telemetry.RetentionDays, 30, 730);
    }

    public void UpdateDataset(CanDataset dataset)
    {
        UpdateInventorySources(dataset);
        CurrentSourceFiles.Clear();
        foreach (var source in dataset.SourceFiles.OrderBy(source => source.Logger, StringComparer.Ordinal)
                     .ThenBy(source => source.Session, StringComparer.Ordinal).ThenBy(source => source.Name, StringComparer.Ordinal))
            CurrentSourceFiles.Add(new DatasetSourceRow(source));
        CurrentSourceLogPath = dataset.SourceLogPath;
        CurrentSourceDbcPath = dataset.SourceDbcPath;
        var machines = CurrentSourceFiles.Select(row => row.Machine).Distinct(StringComparer.Ordinal);
        var loggers = CurrentSourceFiles.Select(row => row.Logger).Distinct(StringComparer.Ordinal);
        var sessions = dataset.SourceFiles.Where(source => source.Session is not null)
            .Select(source => (source.Logger, source.Session)).Distinct().Count();
        CurrentMeasurementSummary =
            $"Machine: {string.Join(", ", machines.DefaultIfEmpty("Onbekend"))}\n" +
            $"Logger: {string.Join(", ", loggers.DefaultIfEmpty("Niet beschikbaar"))}\n" +
            $"Geopend: {CurrentSourceFiles.Count:N0} logbestand(en) · {sessions:N0} herkenbare sessie(s)\n" +
            $"Sessies: {string.Join(", ", dataset.SourceFiles.Select(source => source.Session).Where(session => session is not null).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).DefaultIfEmpty("Niet beschikbaar"))}\n" +
            (dataset.StartTimeUtc is { } sourceStart
                ? $"Loggerklok bij meetstart: {MeasurementTimestamp.FormatLocal(sourceStart, dataset.FirstRecordOffsetNanoseconds)}\n"
                : "Meetstart: niet beschikbaar in de bron\n") +
            $"Klokbetrouwbaarheid: {dataset.ClockQuality}\n" +
            $"Interne loggerberichten: {dataset.LoggerDiagnostics.InternalFrameCount:N0} (apart van machineanalyse)\n" +
            $"Dataset: {dataset.Completeness.ToString().ToUpperInvariant()}";
        DecodeDiagnostics = dataset.Diagnostics.DecodeNote;
        var report = dataset.ImportReport;
        var measurementStart = dataset.StartTimeUtc is { } startTimeUtc
            ? $"Loggerklok lokaal: {MeasurementTimestamp.FormatLocal(startTimeUtc, dataset.FirstRecordOffsetNanoseconds)}\nLoggerklok UTC: {MeasurementTimestamp.FormatUtc(startTimeUtc, dataset.FirstRecordOffsetNanoseconds)}\nKlokbetrouwbaarheid: {dataset.ClockQuality}\n"
            : "Meetstart: niet beschikbaar in dit logbestand\n";
        IntegritySummary =
            $"DATASETSTATUS: {dataset.Completeness.ToString().ToUpperInvariant()}\n" +
            $"Appversie: {dataset.ApplicationVersion}\n" +
            measurementStart +
            $"Bron SHA-256: {dataset.SourceLogSha256}\n" +
            $"DBC SHA-256: {dataset.DbcSha256}\n" +
            (report is null
                ? "Importverslag: niet beschikbaar"
                : $"Parser: {report.ParserName}\nImportmodus: {report.Mode.ToString().ToUpperInvariant()}\n" +
                  $"Regels: {report.TotalLines:N0} = non-data {report.NonDataLines:N0} + geaccepteerd {report.AcceptedLines:N0} + afgewezen {report.RejectedLines:N0}\n" +
                  $"Invariant geldig: {(report.IsConsistent ? "JA" : "NEE")}\n" +
                  $"Diagnoses: {report.Issues.Count:N0} ({report.Issues.Count(static issue => issue.Severity == ImportIssueSeverity.Error):N0} fouten)");

        MessageSummaries.Clear();
        foreach (var summary in dataset.MessageSummaries)
        {
            MessageSummaries.Add(summary);
        }
    }

    public void ClearCurrentDataset()
    {
        UpdateInventorySources(null);
        CurrentSourceFiles.Clear();
        CurrentMeasurementSummary = "Geen meting geopend.";
        CurrentSourceLogPath = string.Empty;
        CurrentSourceDbcPath = string.Empty;
        IntegritySummary = "Nog geen dataset geladen.";
        DecodeDiagnostics = string.Empty;
        MessageSummaries.Clear();
    }

    public void WriteBackToSettings(AppSettings settings)
    {
        settings.MachineExportDirectory = MachineExportDirectory?.Trim();
        settings.MachineExportIncludeSamples = MachineExportIncludeSamples;
        settings.LastPlotViewOptions.MaxPointsPerTrace = Math.Clamp(DefaultMaxPointsPerTrace, 200, 200_000);
        settings.LastPlotViewOptions.SubplotHeight = Math.Clamp(DefaultSubplotHeight, 160, 1200);
        settings.LastPlotViewOptions.UseDownsampling = DefaultUseDownsampling;
        settings.LastPlotViewOptions.ShowLegend = DefaultShowLegend;
        settings.LastPlotViewOptions.LinkXAxisAcrossPanels = DefaultLinkXAxisAcrossPanels;
        settings.LastRawFrameFilter.MaxRows = Math.Clamp(DefaultRawMaxRows, 1, 2_000_000);
        settings.Telemetry.Enabled = TelemetryEnabled;
        settings.Telemetry.EndpointUrl = TelemetryEndpointUrl?.Trim() ?? string.Empty;
        settings.Telemetry.EndpointKey = TelemetryEndpointKey?.Trim() ?? string.Empty;
        settings.Telemetry.InstallationId = string.IsNullOrWhiteSpace(TelemetryInstallationId)
            ? Guid.NewGuid().ToString("N")
            : TelemetryInstallationId.Trim();
        settings.Telemetry.RetentionDays = Math.Clamp(TelemetryRetentionDays, 30, 730);
    }

    private async Task ApplyProgramSettingsAsync()
    {
        if (_applySettingsAsync is null)
        {
            SettingsSaveStatus = "Instellingenhandler ontbreekt.";
            return;
        }

        await _applySettingsAsync();
        SettingsSaveStatus = $"Instellingen opgeslagen ({DateTime.Now:HH:mm:ss}).";
    }

    private async Task CheckForUpdatesAsync()
    {
        if (!_updateService.IsInstalled)
        {
            await _telemetryService.TrackEventAsync("update_check_skipped", new Dictionary<string, object?>
            {
                ["source"] = "manual",
                ["reason"] = "not_installed"
            });
            UpdateStatus = "Updates zijn alleen beschikbaar in de geïnstalleerde versie.";
            return;
        }

        UpdateStatus = "Bezig met controleren op updates...";
        var result = await _updateService.CheckForUpdatesAsync();
        await _telemetryService.TrackEventAsync("update_check_completed", new Dictionary<string, object?>
        {
            ["source"] = "manual",
            ["update_available"] = result.UpdateAvailable,
            ["has_error"] = result.Error is not null,
            ["current_version"] = _updateService.CurrentVersion,
            ["new_version"] = result.UpdateAvailable ? result.NewVersion : null
        });

        if (result.Error is not null)
        {
            UpdateStatus = $"Controle mislukt: {result.Error}";
            return;
        }

        if (!result.UpdateAvailable)
        {
            UpdateStatus = $"Je hebt de nieuwste versie ({_updateService.CurrentVersion}).";
            return;
        }

        var confirmed = _messageDialogService.Confirm(
            "Update beschikbaar",
            $"Versie {result.NewVersion} is beschikbaar (huidige versie {_updateService.CurrentVersion}).\n\n" +
            "Nu downloaden en de app herstarten?");
        if (!confirmed)
        {
            await _telemetryService.TrackEventAsync("update_prompt_declined", new Dictionary<string, object?>
            {
                ["source"] = "manual",
                ["new_version"] = result.NewVersion
            });
            UpdateStatus = $"Update {result.NewVersion} beschikbaar, nog niet geïnstalleerd.";
            return;
        }

        try
        {
            UpdateStatus = "Bezig met downloaden van de update...";
            await _updateService.DownloadAndApplyAsync();
        }
        catch (Exception ex)
        {
            UpdateStatus = $"Update mislukt: {ex.Message}";
            await _telemetryService.TrackEventAsync("update_apply_failed", new Dictionary<string, object?>
            {
                ["source"] = "manual",
                ["exception_type"] = ex.GetType().Name
            });
        }
    }
}
