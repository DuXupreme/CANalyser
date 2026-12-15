using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using CanAnalyzer.App.Services;
using CanAnalyzer.Core.Parsing;

namespace CanAnalyzer.App.Infrastructure;

public sealed partial class OnlineLogService
{
    // Do not persist signed URLs, raw bytes or decisions across application launches.
    private readonly ConcurrentDictionary<DiagnosticRevision, bool> _diagnostics = new();
    private readonly record struct DiagnosticRevision(string Key, string? Version, string? ETag, long Size, string? Sha256)
    {
        internal static DiagnosticRevision Of(OnlineLogFile f) => new(f.Key, f.ObjectVersion, f.ETag, f.SizeBytes, f.Sha256);
    }

    private async Task<OnlineLogQueryResult> IdentifyDiagnosticsAsync(OnlineLogQueryResult result, CancellationToken token)
    {
        // A 104 KiB machine log is entirely possible. Size only bounds the work.
        // Inspect one bounded batch of fresh candidates per refresh, newest first.
        if (_diagnostics.Count > 4096) _diagnostics.Clear();
        var candidates = result.Files.Where(f =>
                f.SizeBytes is >= 100 * 1024 and <= Mdf4DiagnosticClassifier.MaximumBytes &&
                f.Name.EndsWith(".mf4", StringComparison.OrdinalIgnoreCase) &&
                f.Annotation?.Excluded != true && (!f.RequiresAnnotationCheck || f.Annotation is not null) &&
                !string.IsNullOrWhiteSpace(f.ObjectVersion) && !string.IsNullOrWhiteSpace(f.ETag) &&
                !_diagnostics.ContainsKey(DiagnosticRevision.Of(f)))
            .DistinctBy(f => f.Key).ToArray();
        if (candidates.Length != 0)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                foreach (var group in candidates.Take(200).GroupBy(f => f.RequiresAnnotationCheck || f.Annotation is not null))
                {
                    var batch = group.ToDictionary(f => f.Key, StringComparer.Ordinal);
                    var plan = await RequestDownloadPlanAsync(batch.Keys.ToArray(), timeout.Token,
                        group.Key ? group.Select(f => f.ToSelection()).ToArray() : null).ConfigureAwait(false);
                    if (plan.Files is null || plan.Files.Length != batch.Count ||
                        plan.Files.Select(f => f.Key).Distinct().Count() != batch.Count) continue;
                    var options = new ParallelOptions { CancellationToken = timeout.Token, MaxDegreeOfParallelism = 4 };
                    await Parallel.ForEachAsync(plan.Files, options, async (entry, ct) =>
                    {
                        if (entry.Key is null || !batch.TryGetValue(entry.Key, out var file) ||
                            entry.SizeBytes != file.SizeBytes || entry.ObjectVersion != file.ObjectVersion ||
                            entry.ETag != file.ETag) return;
                        try
                        {
                            using var response = await OpenVerifiedDownloadAsync(plan, entry, file.ToSelection(),
                                ValidateDownloadUri(entry.Url), group.Key, ct).ConfigureAwait(false);
                            if (response.StatusCode != HttpStatusCode.OK) return;
                            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            var data = new byte[(int)file.SizeBytes + 1];
                            int length = await stream.ReadAtLeastAsync(data, data.Length, false, ct).ConfigureAwait(false);
                            if (length != file.SizeBytes) return;
                            if (entry.Sha256 is not null || file.Sha256 is not null)
                            {
                                string hash = Convert.ToHexString(SHA256.HashData(data.AsSpan(0, length)));
                                if (entry.Sha256 is not null && !hash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase) ||
                                    file.Sha256 is not null && !hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) return;
                            }
                            _diagnostics[DiagnosticRevision.Of(file)] =
                                Mdf4DiagnosticClassifier.IsDiagnosticOnly(data.AsSpan(0, length));
                        }
                        catch (Exception ex) when (IsProbeFailure(ex) && !ct.IsCancellationRequested)
                        {
                            // Leave this object visible and retry on the next refresh.
                        }
                    }).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (IsProbeFailure(ex))
            {
                // Optional inspection must not prevent a successful catalogue query.
            }
        }
        token.ThrowIfCancellationRequested();
        return result with
        {
            UncheckedDiagnosticCandidates = candidates.Count(f => !_diagnostics.ContainsKey(DiagnosticRevision.Of(f))),
            Files = result.Files.Select(f =>
                f.Annotation?.Excluded != true && _diagnostics.TryGetValue(DiagnosticRevision.Of(f), out var only) && only
                    ? f with { IsDiagnosticOnly = true } : f).ToArray()
        };
    }

    private static bool IsProbeFailure(Exception ex) => ex is HttpRequestException or IOException or
        InvalidDataException or OperationCanceledException or JsonException or FormatException or InvalidOperationException;
}
