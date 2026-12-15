using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CanAnalyzer.App.Infrastructure;
using CanAnalyzer.App.Models;
using CanAnalyzer.App.Services;
using CanAnalyzer.Core.Domain;

namespace CanAnalyzer.App.Views;

public partial class OnlineLogsWindow : Window
{
    private readonly IOnlineLogService _onlineLogService;
    private readonly IOnlineLogSelectionHistoryStore _historyStore;
    private readonly CancellationTokenSource _windowCts = new();
    private int _maximumSelection = Mdf4ImportLimits.MaximumFiles;
    private bool _isTruncated;
    private int _unknownRecordingTimes;
    private int _uncheckedDiagnostics;
    private HashSet<string>? _keysToRestore;
    private string? _restoreNotice;
    private string? _loadError;
    private CancellationTokenSource? _busyIndicatorDelay;
    private bool _annotationsAvailable;
    private readonly HashSet<string> _diagnosticKeys = new(StringComparer.Ordinal);
    private bool _changingSelection;

    public OnlineLogsWindow(IOnlineLogService onlineLogService, IOnlineLogSelectionHistoryStore historyStore)
    {
        InitializeComponent();
        _onlineLogService = onlineLogService;
        _historyStore = historyStore;
        DataContext = this;
        System.Windows.Data.CollectionViewSource.GetDefaultView(Rows).Filter = item =>
            item is OnlineLogRow row && IsRowVisible(row);
        MachineBox.ItemsSource = OnlineMachineCatalog.Machines;
        MachineBox.SelectedIndex = 0;
        FromPicker.SelectedDate = DateTime.Today.AddDays(-7);
        ToPicker.SelectedDate = DateTime.Today;
        ReloadHistory();
        UpdateAuthenticationStatus();
        Loaded += OnLoaded;
        Closed += (_, _) => { _windowCts.Cancel(); HideLoadingPanel(); };
    }

    public ObservableCollection<OnlineLogRow> Rows { get; } = [];
    public string? DownloadedArchivePath { get; private set; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Finish WPF's Loaded event before a fast 401 response opens a modal login.
        // A nested dialog during the load broadcast can prevent its own Loaded event.
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (!_windowCts.IsCancellationRequested) await RefreshAsync();
    }
    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void ClearRows()
    {
        _uncheckedDiagnostics = 0;
        Rows.Clear();
        _diagnosticKeys.Clear();
    }

    private async Task RefreshAsync()
    {
        if (_keysToRestore is null) _restoreNotice = null;
        if (MachineBox.SelectedValue is not string machineId || FromPicker.SelectedDate is not DateTime from || ToPicker.SelectedDate is not DateTime to)
        {
            MessageBox.Show(this, "Kies een machine en een geldige begin- en einddatum.", "Online logs", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (from.Date > to.Date)
        {
            MessageBox.Show(this, "De begindatum ligt na de einddatum.", "Online logs", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetBusy(true, "Online loglijst ophalen...");
        _annotationsAvailable = false;
        _loadError = null;
        try
        {
            var fromUtc = new DateTimeOffset(from.Date).ToUniversalTime();
            var toUtc = new DateTimeOffset(to.Date.AddDays(1)).ToUniversalTime();
            var result = await WithAuthenticationAsync(() =>
                _onlineLogService.GetLogsAsync(machineId, fromUtc, toUtc, SelectedTimeBasis, _windowCts.Token));
            ClearRows();
            _maximumSelection = result.MaximumSelection;
            _isTruncated = result.Truncated;
            _unknownRecordingTimes = result.UnknownRecordingTimes;
            _uncheckedDiagnostics = result.UncheckedDiagnosticCandidates;
            _annotationsAvailable = result.AnnotationsAvailable;
            bool CanSelect(OnlineLogFile file) => file.Annotation?.Excluded != true &&
                (!file.IsDiagnosticOnly || ShowDiagnosticsBox.IsChecked == true);
            var newestFile = result.Files.Where(file => CanSelect(file) &&
                    (SelectedTimeBasis == "uploaded" || file.RecordedAt.HasValue))
                .OrderByDescending(file => SelectedTimeBasis == "uploaded" ? file.UploadedAt : file.RecordedAt).FirstOrDefault();
            var restoreKeys = _keysToRestore;
            foreach (var file in result.Files)
            {
                if (file.IsDiagnosticOnly) _diagnosticKeys.Add(file.Key);
                var row = new OnlineLogRow
                {
                    IsSelected = CanSelect(file) && (restoreKeys is not null
                        ? restoreKeys.Contains(file.Key)
                        : newestFile is not null &&
                          string.Equals(file.Logger, newestFile.Logger, StringComparison.Ordinal) &&
                          string.Equals(file.Session, newestFile.Session, StringComparison.Ordinal)),
                    Key = file.Key,
                    Name = file.Name,
                    Machine = file.Machine,
                    Logger = file.Logger,
                    Session = file.Session,
                    RecordedAt = file.RecordedAt,
                    UploadedAt = file.UploadedAt,
                    SizeBytes = file.SizeBytes,
                    Provenance = file
                };
                row.PropertyChanged += OnRowPropertyChanged;
                Rows.Add(row);
            }

            if (restoreKeys is not null)
            {
                var restored = Rows.Count(row => row.IsSelected);
                _restoreNotice = restored == restoreKeys.Count
                    ? $"Recente selectie hersteld: {restored:N0} bestand(en)."
                    : $"Van de recente selectie zijn {restored:N0} van {restoreKeys.Count:N0} bestand(en) zichtbaar en geselecteerd.";
                _keysToRestore = null;
            }

        }
        catch (OnlineLogSignInCanceledException)
        {
            ClearRows();
            _isTruncated = false;
            _unknownRecordingTimes = 0;
            _loadError = "Aanmelden geannuleerd. Klik op Vernieuwen om opnieuw aan te melden.";
        }
        catch (OperationCanceledException) when (_windowCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ClearRows();
            _isTruncated = false;
            _unknownRecordingTimes = 0;
            _loadError = "Online logs konden niet worden opgehaald. Klik op Vernieuwen om opnieuw te proberen.";
            MessageBox.Show(this, ex.Message, "Online logs ophalen mislukt", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateSelectionStatus();
        }
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        LogsGrid.CommitEdit();
        var selected = Rows.Where(static row => row.IsSelected).ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Selecteer minimaal één MF4-bestand.", "Online logs", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var selections = CreateSelectionWithOmissions(selected);
        if (selections.Length > _maximumSelection)
        {
            MessageBox.Show(this, $"Selecteer maximaal {_maximumSelection:N0} bestanden per analyse.", "Online logs", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var validation = ValidateSelection(selections);
        if (!validation.IsValid)
        {
            MessageBox.Show(this, validation.Message, "Deze bestanden kunnen niet samen", MessageBoxButton.OK, MessageBoxImage.Information);
            UpdateSelectionStatus();
            return;
        }

        if (MachineBox.SelectedItem is OnlineMachine machine && FromPicker.SelectedDate is DateTime from && ToPicker.SelectedDate is DateTime to)
        {
            try
            {
                await _historyStore.RememberAsync(new OnlineLogSelectionHistoryEntry(
                    machine.LoggerId,
                    machine.Name,
                    from.Date,
                    to.Date,
                    DateTimeOffset.UtcNow,
                    selections) { MachineId = machine.MachineId, TimeBasis = SelectedTimeBasis }, CancellationToken.None);
                ReloadHistory();
            }
            catch (Exception)
            {
                // History is a convenience; a write failure must never block the requested download.
            }
        }

        SetBusy(true, $"{selections.Count(file => file.Annotation?.Excluded != true):N0} bestand(en) downloaden...");
        try
        {
            var progress = new Progress<OnlineDownloadProgress>(value =>
            {
                StatusText.Text = value.TotalBytes is > 0
                    ? $"Downloaden: {FormatBytes(value.BytesReceived)} van {FormatBytes(value.TotalBytes.Value)}"
                    : $"Downloaden: {FormatBytes(value.BytesReceived)}";
                LoadingPhase.Text = StatusText.Text;
                LoadingProgress.IsIndeterminate = value.TotalBytes is not > 0;
                if (value.TotalBytes is > 0) LoadingProgress.Value = Math.Clamp(value.BytesReceived * 100d / value.TotalBytes.Value, 0, 100);
            });
            DownloadedArchivePath = await WithAuthenticationAsync(() => _onlineLogService.DownloadArchiveAsync(
                selections,
                progress,
                _windowCts.Token));
            DialogResult = true;
        }
        catch (OnlineLogSignInCanceledException)
        {
            SetBusy(false);
            UpdateSelectionStatus();
            StatusText.Text = "Aanmelden geannuleerd. Je selectie blijft behouden; klik op Downloaden en analyseren om opnieuw te proberen.";
        }
        catch (OperationCanceledException) when (_windowCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Download mislukt", MessageBoxButton.OK, MessageBoxImage.Error);
            SetBusy(false);
            UpdateSelectionStatus();
            StatusText.Text = "Download mislukt. Je selectie blijft behouden; probeer opnieuw.";
            StatusText.Foreground = Brushes.Firebrick;
        }
    }

    private void OnSelectSessionClick(object sender, RoutedEventArgs e) => SelectSession(true);

    private async void OnRestoreSelectionClick(object sender, RoutedEventArgs e)
    {
        if (RecentSelectionBox.SelectedItem is not OnlineLogSelectionHistoryEntry entry) return;
        MachineBox.SelectedValue = entry.EffectiveMachineId;
        FromPicker.SelectedDate = entry.FromDate.Date;
        ToPicker.SelectedDate = entry.ToDate.Date;
        TimeBasisBox.SelectedValue = entry.TimeBasis == "uploaded" ? "uploaded" : "recording";
        _keysToRestore = entry.Files.Select(file => file.Key).ToHashSet(StringComparer.Ordinal);
        _restoreNotice = null;
        await RefreshAsync();
    }
    private void OnDeselectSessionClick(object sender, RoutedEventArgs e) => SelectSession(false);
    private void SelectSession(bool selected)
    {
        LogsGrid.CommitEdit();
        if (LogsGrid.SelectedItem is not OnlineLogRow active) return;
        SetSelection(Rows.Where(row => row.Logger == active.Logger && row.Session == active.Session), selected);
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => SetSelection(Rows, true);
    private void OnSelectNoneClick(object sender, RoutedEventArgs e) => SetSelection(Rows, false);

    private void SetSelection(IEnumerable<OnlineLogRow> rows, bool selected)
    {
        _changingSelection = true;
        try
        {
            foreach (var row in rows) row.IsSelected = selected && !row.IsExcluded && IsRowVisible(row);
        }
        finally { _changingSelection = false; }
        UpdateSelectionStatus();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_changingSelection && e.PropertyName == nameof(OnlineLogRow.IsSelected)) UpdateSelectionStatus();
    }

    private void UpdateSelectionStatus()
    {
        if (!IsLoaded || !RefreshButton.IsEnabled) return;
        var selected = Rows.Where(static row => row.IsSelected).ToArray();
        var selection = CreateSelectionWithOmissions(selected);
        var validation = ValidateSelection(selection);
        var withinMaximum = selection.Length <= _maximumSelection;
        var withinSize = selection.Sum(static file => file.SizeBytes) <= Mdf4ImportLimits.MaximumBytes &&
                         selection.All(static file => file.SizeBytes >= 0 && file.SizeBytes <= Mdf4ImportLimits.MaximumFileBytes);
        ShowDiagnosticsBox.Content = $"Loggerdiagnostiek tonen ({_diagnosticKeys.Count:N0})";
        if (_loadError is not null)
        {
            StatusText.Text = _loadError;
            StatusText.Foreground = Brushes.Firebrick;
            DownloadButton.IsEnabled = false;
            return;
        }
        if (Rows.Count == 0)
        {
            StatusText.Text = "Geen MF4-bestanden gevonden met de gekozen datum in deze periode.";
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(94, 107, 117));
        }
        else if (LogsGrid.Items.Count == 0)
        {
            StatusText.Text = _diagnosticKeys.Count == Rows.Count
                ? "Deze periode bevat alleen loggerdiagnostiek. Vink ‘Loggerdiagnostiek tonen’ aan om de bestanden te bekijken."
                : "Alle gevonden bestanden zijn verborgen. Pas de filters voor loggerdiagnostiek of gemarkeerde bestanden aan.";
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(94, 107, 117));
        }
        else if (!withinMaximum)
        {
            StatusText.Text = $"Selecteer maximaal {_maximumSelection:N0} bestanden per analyse. Kies één sessie of een korter deel daarvan.";
            StatusText.Foreground = Brushes.Firebrick;
        }
        else if (!withinSize)
        {
            StatusText.Text = "De selectie is groter dan 4 GB of bevat een bestand groter dan 512 MB. Kies een kleinere periode.";
            StatusText.Foreground = Brushes.Firebrick;
        }
        else if (!validation.IsValid)
        {
            StatusText.Text = validation.Message;
            StatusText.Foreground = Brushes.Firebrick;
        }
        else
        {
            var sessionText = $" uit {selected.Select(row => (row.Logger, row.Session)).Distinct().Count()} sessie(s)";
            var downloadBytes = selection.Where(file => file.Annotation?.Excluded != true).Sum(file => file.SizeBytes);
            StatusText.Text = $"{selected.Length:N0} van {LogsGrid.Items.Count:N0} bestand(en){sessionText} geselecteerd, " +
                              $"{FormatBytes(downloadBytes)}." +
                              (_isTruncated ? " Er zijn meer resultaten; kies een kortere periode om alles te zien." : string.Empty);
            var intermediate = selection.Count(file => file.Annotation?.Excluded != true && _diagnosticKeys.Contains(file.Key));
            if (ShowDiagnosticsBox.IsChecked != true && intermediate > 0)
                StatusText.Text += $" Voor een complete reeks bevat de download ook {intermediate:N0} tussenliggende bestand(en) met alleen loggerdiagnostiek.";
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(94, 107, 117));
        }
        if (!string.IsNullOrWhiteSpace(_restoreNotice)) StatusText.Text = _restoreNotice + " " + StatusText.Text;
        if (_uncheckedDiagnostics > 0)
            StatusText.Text += $" {_uncheckedDiagnostics:N0} kleine bestand(en) nog niet gecontroleerd. Klik op Vernieuwen om door te gaan.";
        if (_unknownRecordingTimes > 0)
            StatusText.Text += $" Van {_unknownRecordingTimes:N0} bestand(en) is de meettijd niet leesbaar." +
                (SelectedTimeBasis == "recording" ? " Deze vallen buiten de loggerdatumselectie." : " De ontvangsttijd blijft beschikbaar.");
        var excluded = selection.Count(file => file.Annotation?.Excluded == true);
        if (excluded > 0) StatusText.Text += $" {excluded} gemarkeerd tussendeel wordt bewust uitgesloten en in het manifest verantwoord.";
        if (!_annotationsAvailable) StatusText.Text += " Gedeelde markeringen zijn onbekend of niet beschikbaar.";
        StatusText.Text += " Dit zijn online beschikbare bestanden. Nog te uploaden bestanden op de SD-kaart: onbekend.";
        DownloadButton.IsEnabled = selected.Any(row => !row.IsExcluded) && withinMaximum && withinSize && validation.IsValid;
    }

    private void ReloadHistory()
    {
        var entries = _historyStore.Load();
        RecentSelectionBox.ItemsSource = entries;
        RecentSelectionBox.SelectedIndex = entries.Count > 0 ? 0 : -1;
        RecentSelectionBox.IsEnabled = entries.Count > 0;
        RestoreSelectionButton.IsEnabled = entries.Count > 0;
        RecentSelectionHint.Text = entries.Count > 0
            ? "Je laatste vijf downloadselecties blijven bewaard na opnieuw starten."
            : "Nog geen eerdere online selectie opgeslagen.";
    }

    private static OnlineLogSelection[] CreateSelections(IEnumerable<OnlineLogRow> rows) => rows
        .Select(static row => row.Provenance?.ToSelection() ?? new OnlineLogSelection(row.Key, row.Name, row.Logger, row.Session, row.SizeBytes)
        {
            RawRecordedAtUtc = row.RecordedAt, UploadedAtUtc = row.UploadedAt == default ? null : row.UploadedAt, MachineName = row.Machine
        })
        .ToArray();

    private static OnlineLogSequenceValidation ValidateSelection(IReadOnlyList<OnlineLogSelection> files) =>
        OnlineLogSequencePolicy.Validate(files
            .Select(static file => new OnlineLogPartIdentity(file.Logger, file.Session, file.Name))
            .ToArray());

    private void SetBusy(bool busy, string? status = null)
    {
        HideLoadingPanel();
        if (busy)
        {
            LoadingPhase.Text = status ?? "Online logs verwerken...";
            LoadingProgress.IsIndeterminate = true;
            var delay = new CancellationTokenSource();
            _busyIndicatorDelay = delay;
            _ = RevealLoadingPanelAsync(delay.Token);
        }
        MachineBox.IsEnabled = !busy;
        FromPicker.IsEnabled = !busy;
        ToPicker.IsEnabled = !busy;
        TimeBasisBox.IsEnabled = !busy;
        ShowExcludedBox.IsEnabled = !busy;
        ShowDiagnosticsBox.IsEnabled = !busy;
        AnnotationReasonBox.IsEnabled = !busy && _annotationsAvailable;
        MarkExcludedButton.IsEnabled = !busy && _annotationsAvailable;
        UnmarkExcludedButton.IsEnabled = !busy && _annotationsAvailable;
        RefreshButton.IsEnabled = !busy;
        SignOutButton.IsEnabled = !busy;
        UpdateAuthenticationStatus();
        RecentSelectionBox.IsEnabled = !busy && RecentSelectionBox.Items.Count > 0;
        RestoreSelectionButton.IsEnabled = !busy && RecentSelectionBox.Items.Count > 0;
        LogsGrid.IsEnabled = !busy;
        DownloadButton.IsEnabled = !busy;
        if (status is not null) StatusText.Text = status;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private async Task RevealLoadingPanelAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(200, cancellationToken);
            if (!cancellationToken.IsCancellationRequested && !_windowCts.IsCancellationRequested)
                LoadingPanel.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
    }

    private void HideLoadingPanel()
    {
        _busyIndicatorDelay?.Cancel(); _busyIndicatorDelay?.Dispose(); _busyIndicatorDelay = null;
        LoadingPanel.Visibility = Visibility.Collapsed;
    }

    private Task<T> WithAuthenticationAsync<T>(Func<Task<T>> operation) =>
        OnlineLogAuthenticationFlow.RunAsync(operation, credentialsRejected =>
        {
            var login = new OnlineLogLoginWindow(_onlineLogService, credentialsRejected) { Owner = this };
            var submitted = login.ShowDialog() == true;
            if (!submitted) _onlineLogService.ClearCredentials();
            UpdateAuthenticationStatus();
            return submitted;
        }, _windowCts.Token);

    private void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        try { _onlineLogService.ClearCredentials(); }
        catch (OnlineLogCredentialStorageException ex)
        {
            MessageBox.Show(this, ex.Message, "Afmelden mislukt", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        ClearRows();
        _isTruncated = false;
        _unknownRecordingTimes = 0;
        _restoreNotice = null;
        _loadError = "Je bent afgemeld. Klik op Vernieuwen om opnieuw aan te melden.";
        UpdateAuthenticationStatus();
        UpdateSelectionStatus();
    }

    private void UpdateAuthenticationStatus() => SignOutButton.Visibility =
        _onlineLogService.AuthenticationUserName is null ? Visibility.Collapsed : Visibility.Visible;

    private static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / 1024d / 1024d:N1} MB"
        : $"{bytes / 1024d:N0} kB";

}
