using System.Diagnostics;

namespace CanAnalyzer.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Called once by the shell constructor after its child viewmodels have been assigned.
    private void InitializeAnalysisStorage()
    {
        SettingsDiagnostics.BindAnalysisStorageHandlers(CloseAndClearStorageAsync,
            all => !_disposed && !IsBusy && (all || _dataset is not null));
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(IsAnyBusy) or nameof(IsBusy))
                SettingsDiagnostics.NotifyStorageStateChanged();
        };
    }

    private async Task CloseAndClearStorageAsync(bool all)
    {
        if (_disposed || IsBusy)
            throw new InvalidOperationException("Wacht tot de huidige import of berekening klaar is voordat je de dataset sluit.");
        if (all && AnotherInstanceRunning())
            throw new InvalidOperationException("Sluit eerst de andere CANalyser-vensters. Oudere versies kunnen de cache nog gebruiken.");

        IsBusy = true; // Block replacement imports until both the dataset and its download are retired.
        try
        {
            ProgressLabel = "Cache opruimen...";
            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await SettingsDiagnostics.ClearStorageAsync(all, _dataset is null ? null : CloseDatasetAsync, removed);
            if (removed.Count == 0) return;
            var clearSelection = LogFilePath is not null && removed.Contains(LogFilePath);
            if (clearSelection) LogFilePath = null;
            var removedRecent = LoadedSettings.RecentLogFiles.RemoveAll(removed.Contains);
            foreach (var path in SettingsDiagnostics.RecentLogFiles.Where(removed.Contains).ToArray())
                SettingsDiagnostics.RecentLogFiles.Remove(path);
            if (clearSelection || removedRecent > 0)
                await _settingsStore.SaveAsync(LoadedSettings, CancellationToken.None);
        }
        finally
        {
            ProgressLabel = "Klaar.";
            ProgressValue = 0;
            IsBusy = false;
            SettingsDiagnostics.NotifyStorageStateChanged();
        }
    }

    private async Task CloseDatasetAsync()
    {
        ProgressLabel = "Analyses stoppen en dataset sluiten...";
        await Analysis.CancelAndWaitAsync();
        await JoystickAnalytics.CancelAndWaitAsync();
        await Analysis.ActiveUsage.CancelAndWaitAsync();
        await Busmaster.CancelAndWaitAsync();
        ReleaseCurrentDataset();
        HasRepairablePartialImport = false;
        StatusText = "Dataset gesloten. Bronbestanden en opgeslagen profielen blijven behouden.";
        ProgressLabel = "Cache opruimen...";
    }

    private static bool AnotherInstanceRunning()
    {
        // Legacy stores do not keep their payload handles open between reads.
        foreach (var name in new[] { "CanAnalyzer", "CANalyser" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Any(process => process.Id != Environment.ProcessId)) return true;
            }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        return false;
    }
}
