using System.Text.Json;
using System.Text.Json.Serialization;
namespace AirFlash.Core;

public sealed record MemberTransportMetrics(string Host, long? PacketsSent, long? SendErrors, long? SyncErrors,
    long? RetransmitRequests, long? RetransmitsSent, long? RetransmitMissing, long? RetransmitExpired,
    long? RetransmitQueueDrops, long? RetransmitSendErrors, double? FeedbackRttMs, long? FeedbackFailures,
    bool? FeedbackDelayed, long? EventMessages, double? ReceiverLatencyMs, bool? ReceiverLatencyEstimated)
{
    /// <summary>Anonymous identifier used by this playback's retained counter changes.</summary>
    public long? HistoryMemberId { get; init; }
    public long? RequestedPackets { get; init; }
    public long? CoalescedRequests { get; init; }
    public long? BackupPackets { get; init; }
    public long? BackupErrors { get; init; }
    public long? MinRepairSlackUs { get; init; }
    public long? FeedbackSuccesses { get; init; }
    public bool? PtpReady { get; init; }
    public bool? PtpRequired { get; init; }
    /// Receiver-to-local PTP offset. Logged every minute so a drifting or
    /// jittering path can be told apart from a sender-side scheduling problem.
    public double? PtpOffsetNs { get; init; }
    public double? PtpRoundTripUs { get; init; }
    public double? PtpJitterUs { get; init; }
    public long? PtpLastExchangeAgeMs { get; init; }
    public static MemberTransportMetrics Parse(JsonElement member)
    {
        var media = member.TryGetProperty("media", out var m) && m.ValueKind == JsonValueKind.Object ? m : JsonSerializer.SerializeToElement(new { });
        var health = member.TryGetProperty("health", out var h) && h.ValueKind == JsonValueKind.Object ? h : JsonSerializer.SerializeToElement(new { });
        return new MemberTransportMetrics(member.Text("host", "—"), media.Integer("packets_sent"), media.Integer("media_send_errors"), media.Integer("sync_send_errors"),
            media.Integer("retransmit_requests"), media.Integer("retransmits_sent"), media.Integer("retransmit_missing"), media.Integer("retransmit_expired"),
            media.Integer("retransmit_queue_drops"), media.Integer("retransmit_send_errors"), health.Number("feedback_rtt_ms"), health.Integer("feedback_failures"),
            health.Boolean("feedback_delayed"), health.Integer("event_messages"), media.Number("receiver_latency_ms"), media.Boolean("receiver_latency_estimated"))
            {
                RequestedPackets = media.Integer("retransmit_requested_packets"),
                CoalescedRequests = media.Integer("retransmit_coalesced"),
                BackupPackets = media.Integer("retransmit_backups"),
                BackupErrors = media.Integer("retransmit_backup_errors"),
                MinRepairSlackUs = media.Integer("retransmit_min_slack_us"),
                FeedbackSuccesses = health.Integer("feedback_successes"), PtpReady = member.Boolean("ptp_ready"), PtpRequired = member.Boolean("ptp_required"),
                PtpOffsetNs = member.Number("ptp_offset_ns"), PtpRoundTripUs = member.Number("ptp_round_trip_us"),
                PtpJitterUs = member.Number("ptp_jitter_us"), PtpLastExchangeAgeMs = member.Integer("ptp_last_exchange_age_ms")
            };
    }
}
public sealed record TransportMetrics(double? SessionUptimeMs, long? SenderLateRecoveries, long? SkippedPackets, double? MaxSendLatenessUs, IReadOnlyList<MemberTransportMetrics> Members, double? LatenessP50Ms = null, double? LatenessP99Ms = null, double? IntervalLatenessP99Ms = null,
    long? SessionEpoch = null, long? UnderrunsActive = null, long? UnderrunsIdle = null, LatencyRuntime? Latency = null)
{
    public static TransportMetrics Parse(JsonElement item)
    {
        var lateness = item.TryGetProperty("lateness", out var histogram) && histogram.ValueKind == JsonValueKind.Object ? histogram : default;
        return new(item.Number("session_uptime_ms"), item.Integer("sender_late_recoveries"), item.Integer("skipped_packets"), item.Number("max_send_lateness_us"),
            item.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Array ? members.EnumerateArray().Select(MemberTransportMetrics.Parse).ToArray() : [],
            lateness.ValueKind == JsonValueKind.Object ? lateness.Number("p50_ms") : null,
            lateness.ValueKind == JsonValueKind.Object ? lateness.Number("p99_ms") : null,
            item.TryGetProperty("lateness_interval", out var interval) && interval.ValueKind == JsonValueKind.Object ? interval.Number("p99_ms") : null,
            item.Integer("session_epoch"), item.Integer("underruns_active"), item.Integer("underruns_idle"), LatencyRuntime.Parse(item));
    }
}
public sealed record EngineNotice(string Code, string Host, string Channel, string Message, bool? Retryable = null, string? Reason = null)
{
    public static EngineNotice Parse(JsonElement item)
    {
        var reason = item.Text("reason");
        return new(item.Text("code", "engine_error"), item.Text("host"), item.Text("channel"), item.Text("message", L.Get("Audio engine error.")), item.Boolean("retryable"), string.IsNullOrEmpty(reason) ? null : reason);
    }
    public string Detail => string.Join(" · ", new[] { Message, Host, Channel, Code }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
public sealed record PlaybackDiagnostics(long ReconnectCount = 0, EngineNotice? LastFault = null, StreamMetrics? CaptureBeforeFault = null,
    TransportMetrics? TransportBeforeFault = null, TransportMetrics? Transport = null, IReadOnlyList<EngineNotice>? Warnings = null,
    IReadOnlyList<JsonElement>? Negotiated = null, JsonElement? ClockStatus = null, JsonElement? SchedulerStatus = null)
{
    public IReadOnlyList<PlaybackCounterDelta>? CounterDeltaHistory { get; init; }

    // Build the key when diagnostics are serialized. An observation survives
    // its receiver leaving, and its host expires with the last retained delta.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<long, string>? CounterHistoryMembers
    {
        get
        {
            Dictionary<long, string>? hosts = null;
            foreach (var interval in CounterDeltaHistory ?? [])
                foreach (var member in interval.Members ?? [])
                    if (member.ObservedHost is { } host)
                        (hosts ??= [])[member.Member] = host;
            return hosts;
        }
    }
}

public sealed record PlaybackCounterDelta(DateTimeOffset ReceivedAt, int Attempt, long? SessionEpoch,
    string Source, IReadOnlyDictionary<string, ulong>? Counters, IReadOnlyList<MemberCounterDelta>? Members = null);

public sealed record MemberCounterDelta(long Member, IReadOnlyDictionary<string, ulong> Counters)
{
    internal string? ObservedHost { get; init; }
}
