using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CanAnalyzer.App.Services;
using CanAnalyzer.App.Views;
using Xunit;

namespace CanAnalyzer.App.Tests;

public sealed class OnlineLogsAnnotationRenderingTests
{
    [Fact]
    public Task SharedAnnotationsRemainVisibleOnRequestAndReceiptFilterUsesExplicitBasis() => PlotRegressionTests.OnDispatcher(async () =>
    {
        var service = new Source();
        var window = new OnlineLogsWindow(service, new History()) { Left = -32000, Top = -32000, Width = 1280, Height = 760,
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            window.Show();
            for (var attempt = 0; attempt < 100 && window.Rows.Count == 0; attempt++) await Task.Delay(10);
            Assert.Equal(3, window.Rows.Count);
            var grid = (DataGrid)window.FindName("LogsGrid");
            Assert.Equal(2, grid.Items.Count);
            ((CheckBox)window.FindName("ShowExcludedBox")).IsChecked = true;
            Assert.Equal(3, grid.Items.Count);
            Assert.Contains(window.Rows, row => row.AnnotationDisplay.Contains("Sensor los"));
            ((ComboBox)window.FindName("TimeBasisBox")).SelectedValue = "uploaded";
            ((Button)window.FindName("RefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("uploaded", service.LastBasis);
            Assert.True(((Button)window.FindName("MarkExcludedButton")).IsEnabled);
            window.UpdateLayout();
            if (Environment.GetEnvironmentVariable("CANALYSER_IMPLEMENTATION_VISUALS") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                var content = (FrameworkElement)window.Content;
                window.Width = 1800; window.Height = 1100;
                content.Margin = new Thickness(0);
                const int width = 1400, height = 760;
                content.Width = width; content.Height = height;
                content.Measure(new Size(width, height)); content.Arrange(new Rect(0, 0, width, height)); content.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.Background);
                content.UpdateLayout();
                var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var drawing = background.RenderOpen())
                {
                    drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
                    drawing.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.Fill }, null, new Rect(0, 0, width, height));
                }
                image.Render(background);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                using var output = File.Create(Path.Combine(directory, "online-log-annotations.png")); encoder.Save(output);
            }
        }
        finally { window.Close(); }
    });

    private static OnlineLogFile FilePart(int session, int part, bool diagnostic) =>
        new($"48EDFD35/{session:D8}/{part:D8}.MF4", $"{part:D8}.MF4", "Testmachine", "48EDFD35", $"{session:D8}",
            DateTimeOffset.UtcNow.Date.AddMinutes(session * 10 + part), DateTimeOffset.UtcNow, 106919)
        {
            ObjectVersion = "test-v1", Annotation = new(false, "", null), IsDiagnosticOnly = diagnostic
        };

    [Fact]
    public Task HideOnlyConfirmedDiagnosticsAndPreserveIntermediateFiles() => PlotRegressionTests.OnDispatcher(async () =>
    {
        OnlineLogFile[] files = [FilePart(2, 1, true), FilePart(1, 3, false), FilePart(1, 2, true), FilePart(1, 1, false)];
        var saved = new OnlineLogSelectionHistoryEntry("48EDFD35", "Testmachine", DateTime.Today.AddDays(-1),
            DateTime.Today, DateTimeOffset.UtcNow, [files[0].ToSelection(), files[1].ToSelection()]);
        var window = new OnlineLogsWindow(new Source { Files = files }, new History(saved))
        {
            Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            window.Show();
            for (var attempt = 0; attempt < 100 && window.Rows.Count == 0; attempt++) await Task.Delay(10);
            var grid = (DataGrid)window.FindName("LogsGrid");
            var diagnostics = (CheckBox)window.FindName("ShowDiagnosticsBox");
            var download = (Button)window.FindName("DownloadButton");
            var status = (TextBlock)window.FindName("StatusText");
            void Click(string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(2, grid.Items.Count);
            Assert.Contains("(2)", Assert.IsType<string>(diagnostics.Content));
            Assert.All(window.Rows, row => Assert.Equal(!row.IsDiagnosticOnly, row.IsSelected));
            Assert.True(download.IsEnabled);
            Assert.Contains("tussenliggende", status.Text);
            Click("RestoreSelectionButton");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(files[1].Key, Assert.Single(window.Rows, row => row.IsSelected).Key);
            grid.SelectedItem = window.Rows[1];
            Click("SelectSessionButton");
            Assert.All(window.Rows, row => Assert.Equal(!row.IsDiagnosticOnly, row.IsSelected));
            diagnostics.IsChecked = true;
            Assert.Equal(4, grid.Items.Count);
            Assert.Contains("Alleen loggerdiagnostiek", window.Rows[0].FileDisplay);
            Click("SelectAllButton");
            Assert.All(window.Rows, row => Assert.True(row.IsSelected));
            diagnostics.IsChecked = false;
            Click("SelectAllButton");
            Assert.All(window.Rows, row => Assert.Equal(!row.IsDiagnosticOnly, row.IsSelected));
            Assert.True(download.IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task DiagnosticOnlyPeriodExplainsEmptyListAndCanBeRevealed() => PlotRegressionTests.OnDispatcher(async () =>
    {
        var source = new Source { Files = [FilePart(222, 1, true), FilePart(222, 2, true)] };
        var window = new OnlineLogsWindow(source, new History())
        {
            Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            window.Show();
            for (var attempt = 0; attempt < 100 && window.Rows.Count == 0; attempt++) await Task.Delay(10);
            var grid = (DataGrid)window.FindName("LogsGrid");
            var download = (Button)window.FindName("DownloadButton");
            var diagnostics = (CheckBox)window.FindName("ShowDiagnosticsBox");
            Assert.Empty(grid.Items);
            Assert.False(download.IsEnabled);
            Assert.Contains("alleen loggerdiagnostiek", ((TextBlock)window.FindName("StatusText")).Text);
            diagnostics.IsChecked = true;
            Assert.Equal(2, grid.Items.Count);
            ((Button)window.FindName("SelectAllButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(download.IsEnabled);
            diagnostics.IsChecked = false;
            Assert.False(download.IsEnabled);
            Assert.All(window.Rows, row => Assert.False(row.IsSelected));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void HiddenDiagnosticsAreIncludedOnlyBetweenSelectedPartsFromTheSameSession()
    {
        var parts = Enumerable.Range(1, 5).Select(i => FilePart(1, i, i % 2 == 1).ToSelection()).ToArray();
        var known = parts.Append(FilePart(2, 3, true).ToSelection()).ToArray();
        var hidden = known.Where(file => file != parts[1] && file != parts[3]).Select(file => file.Key).ToHashSet();
        var selected = OnlineLogSelectionPolicy.IncludeMarkedBetweenSelections([parts[1], parts[3]], known, hidden);
        Assert.Equal(parts[1..4], selected.OrderBy(file => file.Name).ToArray());
        Assert.All(selected, file => Assert.False(file.Annotation!.Excluded));
    }

    private sealed class History(params OnlineLogSelectionHistoryEntry[] entries) : IOnlineLogSelectionHistoryStore
    {
        public IReadOnlyList<OnlineLogSelectionHistoryEntry> Load() => entries;
        public Task RememberAsync(OnlineLogSelectionHistoryEntry entry, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Source : IOnlineLogService
    {
        public OnlineLogFile[]? Files { get; init; }
        public string? AuthenticationUserName => "Testgebruiker";
        public bool RememberCredentials => false;
        public string? LastBasis { get; private set; }
        public void SetCredentials(string username, string password, bool rememberFor30Days = false) { }
        public void ClearCredentials() { }
        public Task<OnlineLogQueryResult> GetLogsAsync(string machineId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken) =>
            GetLogsAsync(machineId, fromUtc, toUtc, "recording", cancellationToken);
        public Task<OnlineLogQueryResult> GetLogsAsync(string machineId, DateTimeOffset fromUtc, DateTimeOffset toUtc, string timeBasis, CancellationToken cancellationToken)
        {
            LastBasis = timeBasis;
            var files = Files ?? Enumerable.Range(1, 3).Select(i => new OnlineLogFile($"48EDFD35/session/{i:D8}.MF4", $"{i:D8}.MF4", "Testmachine", "48EDFD35", "session",
                fromUtc.AddMinutes(i), toUtc.AddHours(-1).AddMinutes(i), 123456)
            { ObjectVersion = "test-v1", Annotation = new(i == 2, i == 2 ? "Sensor los tijdens deze meting" : "", i == 2 ? "test-r1" : null) }).ToArray();
            return Task.FromResult(new OnlineLogQueryResult(files, false, 100, 0) { AnnotationsAvailable = true, DownloadManifestVersion = 2 });
        }
        public Task<string> DownloadArchiveAsync(IReadOnlyList<OnlineLogSelection> files, IProgress<OnlineDownloadProgress>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
