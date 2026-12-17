using System.Text.Json;
namespace AirFlash.Core;

/// <summary>
/// Collects a diagnostic bundle that can be attached to an issue without leaking
/// the user's network or file system.
/// </summary>
/// <remarks>
/// The engine already redacts its own snapshot: hosts and paths become stable
/// pseudonyms and credential-looking fields are dropped. The desktop adds version
/// and runtime information, plus recent numeric playback counter changes when
/// available. Exported history identifies receivers by their anonymous member IDs.
/// </remarks>
public static class DiagnosticExport
{
    /// <summary>Request a redacted snapshot of the current stream. After playback
    /// stops, return the last accepted snapshot if available. Returns null when
    /// the controller has no snapshot for the request.</summary>
    public static Task<JsonElement?> SnapshotAsync(SessionController controller, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(controller);
        return controller.DiagnosticSnapshotAsync(cancellation);
    }

    /// <summary>Build a shareable bundle with the engine summary and counter history from the same request.</summary>
    public static async Task<string> ComposeAsync(string appVersion, string engineVersion, SessionController controller,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(controller);
        var capture = await controller.CaptureDiagnosticsAsync(cancellation).ConfigureAwait(false);
        return Compose(appVersion, engineVersion, capture.Summary, capture.CounterHistory);
    }

    /// <summary>Build a bundle from runtime information and a redacted snapshot.</summary>
    public static string Compose(string appVersion, string engineVersion, JsonElement? snapshot)
        => Compose(appVersion, engineVersion, snapshot, null);

    /// <summary>Build a bundle from runtime information, a redacted snapshot, and
    /// optional recent numeric counter changes.</summary>
    internal static string Compose(string appVersion, string engineVersion, JsonElement? snapshot,
        IReadOnlyList<PlaybackCounterDelta>? counterHistory)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("generated_at", DateTimeOffset.UtcNow.ToString("O"));
            writer.WriteString("app_version", appVersion);
            writer.WriteString("engine_version", engineVersion);
            writer.WriteString("os", Environment.OSVersion.VersionString);
            writer.WriteBoolean("os_64bit", Environment.Is64BitOperatingSystem);
            writer.WriteNumber("processor_count", Environment.ProcessorCount);
            if (snapshot is { } session) { writer.WritePropertyName("session"); session.WriteTo(writer); }
            if (counterHistory is not null)
            {
                writer.WriteStartArray("counter_delta_history");
                foreach (var report in counterHistory.TakeLast(PlaybackCounterHistory.Capacity))
                {
                    if (report.Source is not ("capture_metrics" or "transport_metrics")) continue;
                    var counters = SelectCounters(report.Counters, report.Source == "capture_metrics"
                        ? ["underrun_packets", "padded_frames", "fully_padded_packets", "dropped_frames"]
                        : ["sender_late_recoveries", "skipped_packets"]);
                    // IDs can increase as members leave and rejoin. Bound the number in each report.
                    var members = report.Source == "transport_metrics" ? report.Members?
                        .Where(member => member.Member > 0)
                        .Select(member => new { member = member.Member, counters = SelectCounters(member.Counters,
                            ["retransmit_requests", "retransmits_sent", "retransmit_expired", "retransmit_missing",
                                "retransmit_queue_drops", "media_send_errors", "sync_send_errors"]) })
                        .Where(entry => entry.counters.Count > 0)
                        .DistinctBy(entry => entry.member).Take(PlaybackCounterHistory.MemberCapacity).ToArray() : null;
                    if (counters.Count == 0 && (members is null || members.Length == 0)) continue;
                    JsonSerializer.Serialize(writer, new
                    {
                        received_at = report.ReceivedAt,
                        attempt = report.Attempt,
                        session_epoch = report.SessionEpoch,
                        source = report.Source,
                        counters,
                        members
                    });
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static IReadOnlyDictionary<string, ulong> SelectCounters(IReadOnlyDictionary<string, ulong>? counters, string[] names)
    {
        var selected = new Dictionary<string, ulong>();
        foreach (var name in names)
            if (counters?.TryGetValue(name, out var value) == true && value > 0) selected.Add(name, value);
        return selected;
    }

    public static string Write(string directory, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"AirFlash-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(path, content);
        return path;
    }
}

internal sealed record DiagnosticCapture(JsonElement? Summary, IReadOnlyList<PlaybackCounterDelta>? CounterHistory);
