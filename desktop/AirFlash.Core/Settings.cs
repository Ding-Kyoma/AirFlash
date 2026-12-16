using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
namespace AirFlash.Core;

public sealed class ReceiverOptions : ObservableObject
{
    public void CopyFrom(ReceiverOptions source)
    {
        DisplayName = source.DisplayName; AutoConnect = source.AutoConnect; Hidden = source.Hidden; Volume = source.Volume; LastVolume = source.LastVolume;
        LatencyMode = source.LatencyMode; CustomBufferMs = source.CustomBufferMs; ForceLatency = source.ForceLatency; StandbySeconds = source.StandbySeconds;
        Codec = source.Codec; SampleRate = source.SampleRate; Transport = source.Transport; Timing = source.Timing;
    }
    private string? _displayName;
    public string? DisplayName { get => _displayName; set => Set(ref _displayName, string.IsNullOrWhiteSpace(value) ? null : value.Trim()); }
    private bool? _AutoConnect = null;
    public bool? AutoConnect { get => _AutoConnect; set => Set(ref _AutoConnect, value); }
    private bool _Hidden = false;
    public bool Hidden { get => _Hidden; set => Set(ref _Hidden, value); }
    private int? _Volume = null;
    public int? Volume { get => _Volume; set => Set(ref _Volume, value); }
    /// <summary>
    /// Last audible device volume observed for this receiver. Restored at the
    /// start of the next session; null means the receiver has no history yet.
    /// </summary>
    private int? _LastVolume = null;
    public int? LastVolume { get => _LastVolume; set => Set(ref _LastVolume, value); }
    private string? _LatencyMode = null;
    public string? LatencyMode { get => _LatencyMode; set => Set(ref _LatencyMode, value); }
    private bool? _ForceLatency;
    public bool? ForceLatency { get => _ForceLatency; set => Set(ref _ForceLatency, value); }
    private int? _CustomBufferMs = null;
    public int? CustomBufferMs { get => _CustomBufferMs; set => Set(ref _CustomBufferMs, value); }
    private double? _StandbySeconds = null;
    public double? StandbySeconds { get => _StandbySeconds; set => Set(ref _StandbySeconds, value); }
    private string _codec = "auto", _transport = "auto", _timing = "auto";
    private string? _sampleRate;
    public string Codec { get => _codec; set => Set(ref _codec, value); }
    public string? SampleRate { get => _sampleRate; set => Set(ref _sampleRate, value); }
    public string Transport { get => _transport; set => Set(ref _transport, value); }
    public string Timing { get => _timing; set => Set(ref _timing, value); }
}
public sealed class GroupMemberConfig : ObservableObject
{
    private string _receiverId = "";
    private int _offsetMs;
    public string ReceiverId { get => _receiverId; set => Set(ref _receiverId, value); }
    public int OffsetMs { get => _offsetMs; set => Set(ref _offsetMs, value); }
    public GroupMemberConfig Clone() => new() { ReceiverId = ReceiverId, OffsetMs = OffsetMs };
}
public sealed class SoftwareStereoGroup : ObservableObject
{
    public string Id { get; set; } = "software:" + Guid.NewGuid().ToString("N");
    private string _name = "Stereo", _leftId = "", _rightId = "", _sampleRate = "44100", _groupMode = "software_stereo";
    private int _leftOffsetMs, _rightOffsetMs;
    public string Name { get => _name; set => Set(ref _name, value); }
    public string GroupMode { get => _groupMode; set => Set(ref _groupMode, value); }
    [JsonIgnore] public bool IsMultiRoom => GroupMode == "multi_room";
    public string LeftId { get => _leftId; set => Set(ref _leftId, value); }
    public string RightId { get => _rightId; set => Set(ref _rightId, value); }
    public string SampleRate { get => _sampleRate; set => Set(ref _sampleRate, value); }
    public int LeftOffsetMs { get => _leftOffsetMs; set => Set(ref _leftOffsetMs, value); }
    public int RightOffsetMs { get => _rightOffsetMs; set => Set(ref _rightOffsetMs, value); }
    public ObservableCollection<GroupMemberConfig> Members { get; set; } = [];
    [JsonIgnore] public IEnumerable<string> MemberIds => IsMultiRoom ? Members.Select(m => m.ReceiverId) : [LeftId, RightId];
    /// <summary>
    /// The mixed-group invariant version this saved pair was checked against
    /// (QUESTIONS Q45). 0 means the config predates the invariant and the
    /// one-time migration has not discharged this group yet; once it equals
    /// <see cref="AppSettings.CurrentSchemaVersion"/> a later device TXT change
    /// is runtime drift and is never auto-modified.
    /// </summary>
    public int MixedInvariantVersion { get; set; }
    public SoftwareStereoGroup Clone() => new()
    {
        Id = Id, Name = Name, GroupMode = GroupMode, LeftId = LeftId, RightId = RightId, SampleRate = SampleRate,
        LeftOffsetMs = LeftOffsetMs, RightOffsetMs = RightOffsetMs, MixedInvariantVersion = MixedInvariantVersion,
        Members = new ObservableCollection<GroupMemberConfig>(Members.Select(m => m.Clone()))
    };
    public void CopyFrom(SoftwareStereoGroup source)
    {
        Name = source.Name; GroupMode = source.GroupMode; LeftId = source.LeftId; RightId = source.RightId; SampleRate = source.SampleRate;
        LeftOffsetMs = source.LeftOffsetMs; RightOffsetMs = source.RightOffsetMs; MixedInvariantVersion = source.MixedInvariantVersion;
        Members.Clear();
        foreach (var m in source.Members) Members.Add(m.Clone());
    }
    public void Swap() { (LeftId, RightId) = (RightId, LeftId); (LeftOffsetMs, RightOffsetMs) = (RightOffsetMs, LeftOffsetMs); }
}
public sealed record ManualReceiver(string Id, string Name, string Host, int Port);
public sealed class AppSettings : ObservableObject
{
    /// <summary>Schema 5 introduces the mixed-group invariant (QUESTIONS Q45).</summary>
    public const int CurrentSchemaVersion = 5;
    /// <summary>
    /// Last schema written before the mixed-group invariant. While the one-time
    /// Q45 migration is pending the store keeps the file at this version so a
    /// crash cannot silently skip the split.
    /// </summary>
    public const int PreMixedInvariantSchemaVersion = 4;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    private bool _StartAtLogin = false;
    public bool StartAtLogin { get => _StartAtLogin; set => Set(ref _StartAtLogin, value); }
    private bool _CheckUpdatesOnStartup = true;
    public bool CheckUpdatesOnStartup { get => _CheckUpdatesOnStartup; set => Set(ref _CheckUpdatesOnStartup, value); }
    private bool _MuteWhileStreaming = true;
    public bool MuteWhileStreaming { get => _MuteWhileStreaming; set => Set(ref _MuteWhileStreaming, value); }
    private bool _FollowSystemVolume = false;
    /// <summary>
    /// Set the receiver's hardware volume from the Windows volume, so the
    /// keyboard volume keys and knobs control HomePod directly.
    /// </summary>
    public bool FollowSystemVolume { get => _FollowSystemVolume; set => Set(ref _FollowSystemVolume, value); }
    private bool _AutoConnectOnDiscover = false;
    public bool AutoConnectOnDiscover { get => _AutoConnectOnDiscover; set => Set(ref _AutoConnectOnDiscover, value); }
    private bool _ForceReconnect = false;
    public bool ForceReconnect { get => _ForceReconnect; set => Set(ref _ForceReconnect, value); }
    private int _MaxReconnectAttempts = 5;
    public int MaxReconnectAttempts { get => _MaxReconnectAttempts; set => Set(ref _MaxReconnectAttempts, value); }
    // Retired layout preferences always use the compact panel defaults.
    public bool ShowWiderVolume { get => false; set { } }
    public bool ShowStreamingModes { get => true; set { } }
    public bool ShowMasterControl { get => true; set { } }
    private string _UiLanguage = "system";
    public string UiLanguage { get => _UiLanguage; set => Set(ref _UiLanguage, value); }
    private string _Theme = "system";
    public string Theme { get => _Theme; set => Set(ref _Theme, value); }
    private string _DiscoveryInterfaceId = "";
    public string DiscoveryInterfaceId { get => _DiscoveryInterfaceId; set => Set(ref _DiscoveryInterfaceId, value ?? ""); }
    private EqualizerSettings _equalizer = new();
    public EqualizerSettings Equalizer { get => _equalizer; set => Set(ref _equalizer, value ?? new()); }
    private string _LatencyMode = "normal";
    public string LatencyMode { get => _LatencyMode; set => Set(ref _LatencyMode, value); }
    private bool _ForceLatency;
    public bool ForceLatency { get => _ForceLatency; set => Set(ref _ForceLatency, value); }
    private int _CustomBufferMs = 1000;
    public int CustomBufferMs { get => _CustomBufferMs; set => Set(ref _CustomBufferMs, value); }
    private bool _StandbyEnabled = false;
    public bool StandbyEnabled { get => _StandbyEnabled; set => Set(ref _StandbyEnabled, value); }
    private double _StandbySilenceSeconds = 10;
    public double StandbySilenceSeconds { get => _StandbySilenceSeconds; set => Set(ref _StandbySilenceSeconds, value); }
    private string _CaptureMode = "loopback";
    public string CaptureMode { get => _CaptureMode; set => Set(ref _CaptureMode, value); }
    private string? _CaptureEndpoint = null;
    public string? CaptureEndpoint { get => _CaptureEndpoint; set => Set(ref _CaptureEndpoint, value); }
    private string? _CaptureApplicationPath;
    public string? CaptureApplicationPath { get => _CaptureApplicationPath; set => Set(ref _CaptureApplicationPath, value); }
    private CaptureApplication? _CaptureApplicationInstance;
    [JsonIgnore] public CaptureApplication? CaptureApplicationInstance { get => _CaptureApplicationInstance; set => Set(ref _CaptureApplicationInstance, value); }
    public bool ShouldMuteEndpoint => MuteWhileStreaming && CaptureMode != "application";
    public void RefreshCaptureEndpoint() => Notify(nameof(CaptureEndpoint));
    private int _MasterVolume = 100;
    public int MasterVolume { get => _MasterVolume; set => Set(ref _MasterVolume, value); }
    private bool _BitExactPassthrough = true;
    /// <summary>
    /// Copy the capture through untouched when its rate already matches the
    /// stream rate. On by default: a 1:1 stream has nothing to resample, so
    /// filtering it only costs high-frequency detail.
    /// </summary>
    public bool BitExactPassthrough { get => _BitExactPassthrough; set => Set(ref _BitExactPassthrough, value); }
    public string? LastReceiverId { get; set; }
    public Dictionary<string, ReceiverOptions> Receivers { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> ReceiverAliases { get; set; } = new(StringComparer.Ordinal);
    public ObservableCollection<ManualReceiver> ManualReceivers { get; set; } = [];
    public ObservableCollection<SoftwareStereoGroup> SoftwareGroups { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    public ReceiverOptions Options(string id)
    {
        if (!Receivers.TryGetValue(id, out var options)) Receivers[id] = options = new();
        return options;
    }
    public Receiver WithDisplayName(Receiver receiver) => ReadOptions(receiver.Id).DisplayName is { } name ? receiver with { Name = name } : receiver;
    public ReceiverOptions ReadOptions(string id) => Receivers.GetValueOrDefault(id) ?? new();
    public int Latency(string id)
    {
        var options = ReadOptions(id);
        return (options.LatencyMode ?? LatencyMode) switch { "realtime" => 120, "buffered" => 500, "custom" => Math.Clamp(options.CustomBufferMs ?? CustomBufferMs, 0, 2000), LatencyPolicy.Mode => LatencyPolicy.For(new Receiver(id, id, "")).Initial, _ => 200 };
    }
    /// <summary>Lead for a known receiver: adaptive mode derives it from the topology.</summary>
    public int Latency(Receiver receiver) => LatencyPolicy.Effective(this, receiver);
    public bool ForcesLatency(string id)
    {
        var options = ReadOptions(id);
        return (options.LatencyMode ?? LatencyMode) != LatencyPolicy.Mode && (options.ForceLatency ?? ForceLatency);
    }
    public double Gain(string id) => Math.Clamp(MasterVolume, 0, 100) / 100d;
    public string? SampleRate(Receiver receiver) => receiver.IsSoftwareGroup ? SoftwareGroups.Single(g => g.Id == receiver.Id).SampleRate : ReadOptions(receiver.Id).SampleRate;
    public bool UsesDeviceLatency(Receiver receiver) => receiver.LatencySettingsIds.Any(id =>
    {
        var options = ReadOptions(id);
        return options.LatencyMode is not null || options.ForceLatency is not null || LatencyMode == "custom" && options.CustomBufferMs is not null;
    });
    public string? EffectiveEndpoint => CaptureMode == "endpoint" ? CaptureEndpoint : null;
    public string? Validate()
    {
        if (Receivers is null || ReceiverAliases is null || ManualReceivers is null || SoftwareGroups is null
            || SoftwareGroups.Any(group => group is null) || Receivers.Values.Any(value => value is null))
            return L.Get("Configuration contains invalid receiver or manual-receiver collections.");
        if (UiLanguage is not ("system" or "en" or "zh" or "zh-TW" or "de" or "es" or "fr" or "it" or "pt" or "ja" or "ko" or "ru")) return L.Get("Select a valid language.");
        if (Theme is not ("system" or "dark" or "light")) return L.Get("Select a valid theme.");
        if (DiscoveryInterfaceId is null || (DiscoveryInterfaceId.Length > 0 && !Guid.TryParse(DiscoveryInterfaceId, out _))) return L.Get("Select a valid network interface.");
        if (MasterVolume is < 0 or > 100) return L.Get("Master volume must be between 0 and 100.");
        if (MaxReconnectAttempts is < 1 or > 20) return L.Get("Retry attempts must be between 1 and 20.");
        if (!Modes.Contains(LatencyMode)) return L.Get("Select a valid latency mode.");
        if (Equalizer.Validate() is { } equalizerError) return equalizerError;
        if (CustomBufferMs is < 0 or > 2000) return L.Get("Custom latency must be between 0 and 2000 ms.");
        if (!double.IsFinite(StandbySilenceSeconds) || StandbySilenceSeconds is < 5 or > 300) return L.Get("Standby threshold must be between 5 and 300 seconds.");
        if (CaptureMode is not ("loopback" or "endpoint" or "application")) return L.Get("Select a valid capture mode.");
        if (CaptureMode == "endpoint" && string.IsNullOrWhiteSpace(CaptureEndpoint)) return L.Get("Select a capture endpoint.");
        if (CaptureMode == "application" && string.IsNullOrWhiteSpace(CaptureApplicationPath)) return L.Get("Select an application.");
        foreach (var options in Receivers.Values)
        {
            if (options.Codec is not ("auto" or "pcm" or "alac") || options.Transport is not ("auto" or "realtime" or "buffered") || options.Timing is not ("auto" or "ptp" or "ntp" or "follow")) return L.Get("Invalid receiver stream profile.");
            if (options.SampleRate is not null && !SampleRates.Contains(options.SampleRate)) return L.Get("Select a valid stream sample rate.");
            if (options.Volume is < 0 or > 100) return L.Get("Device volume must be between 0 and 100.");
            if (options.LastVolume is < 0 or > 100) return L.Get("Device volume must be between 0 and 100.");
            if (options.LatencyMode is not null && !Modes.Contains(options.LatencyMode)) return L.Get("Invalid device latency mode.");
            if (options.CustomBufferMs is < 0 or > 2000) return L.Get("Device custom latency must be between 0 and 2000 ms.");
            if (options.StandbySeconds is { } seconds && (!double.IsFinite(seconds) || seconds is < 5 or > 300)) return L.Get("Device standby threshold must be between 5 and 300 seconds.");
        }
        var manualIds = new HashSet<string>(StringComparer.Ordinal);
        if (ManualReceivers.Any(r => r is null || string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.Host) || r.Port is < 1 or > 65535 || !manualIds.Add(r.Id))) return L.Get("Manual receivers require unique, nonempty identifiers and a valid address and port (1–65535).");
        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in SoftwareGroups)
        {
            if (string.IsNullOrWhiteSpace(group.Id) || !group.Id.StartsWith("software:", StringComparison.Ordinal)
                || !groupIds.Add(group.Id) || string.IsNullOrWhiteSpace(group.Name) || !SampleRates.Contains(group.SampleRate)
                || group.Members is null || group.Members.Any(member => member is null))
                return L.Get("Invalid software stereo group.");
            if (group.IsMultiRoom)
            {
                if (group.Members.Count < 2) return L.Get("Multi-room groups require at least two distinct independent receivers.");
                foreach (var member in group.Members)
                {
                    var id = member.ReceiverId;
                    if (string.IsNullOrWhiteSpace(id) || id.StartsWith("software:", StringComparison.Ordinal) || !members.Add(ReceiverIdentity.Resolve(id, ReceiverAliases))) return L.Get("Multi-room groups require distinct independent receivers.");
                    if (member.OffsetMs is < -500 or > 500) return L.Get("Synchronization offset must be between -500 and 500 ms.");
                }
            }
            else
            {
                foreach (var id in new[] { group.LeftId, group.RightId })
                    if (string.IsNullOrWhiteSpace(id) || id.StartsWith("software:", StringComparison.Ordinal) || id.StartsWith("stereo:", StringComparison.Ordinal) || !members.Add(ReceiverIdentity.Resolve(id, ReceiverAliases))) return L.Get("Stereo groups require two distinct independent receivers.");
                if (group.LeftOffsetMs is < -500 or > 500 || group.RightOffsetMs is < -500 or > 500) return L.Get("Synchronization offset must be between -500 and 500 ms.");
            }
        }
        return null;
    }
    public void CopyFrom(AppSettings source)
    {
        SchemaVersion = source.SchemaVersion;
        StartAtLogin = source.StartAtLogin; CheckUpdatesOnStartup = source.CheckUpdatesOnStartup; MuteWhileStreaming = source.MuteWhileStreaming;
        FollowSystemVolume = source.FollowSystemVolume;
        AutoConnectOnDiscover = source.AutoConnectOnDiscover; ForceReconnect = source.ForceReconnect;
        MaxReconnectAttempts = source.MaxReconnectAttempts; UiLanguage = source.UiLanguage; Theme = source.Theme;
        DiscoveryInterfaceId = source.DiscoveryInterfaceId;
        Equalizer.CopyFrom(source.Equalizer);
        LatencyMode = source.LatencyMode; CustomBufferMs = source.CustomBufferMs; ForceLatency = source.ForceLatency;
        StandbyEnabled = source.StandbyEnabled; StandbySilenceSeconds = source.StandbySilenceSeconds;
        CaptureMode = source.CaptureMode; CaptureEndpoint = source.CaptureEndpoint;
        CaptureApplicationPath = source.CaptureApplicationPath; CaptureApplicationInstance = source.CaptureApplicationInstance;
        MasterVolume = source.MasterVolume; LastReceiverId = source.LastReceiverId;
        BitExactPassthrough = source.BitExactPassthrough;
        Extra = source.Extra?.ToDictionary(p => p.Key, p => p.Value.Clone());
        ReceiverAliases = new(source.ReceiverAliases, StringComparer.Ordinal);
        foreach (var group in SoftwareGroups.Where(g => source.SoftwareGroups.All(s => s.Id != g.Id)).ToArray()) SoftwareGroups.Remove(group);
        for (var i = 0; i < source.SoftwareGroups.Count; i++)
        {
            var next = source.SoftwareGroups[i]; var current = SoftwareGroups.FirstOrDefault(g => g.Id == next.Id);
            if (current is null) SoftwareGroups.Insert(i, next.Clone());
            else { current.CopyFrom(next); var index = SoftwareGroups.IndexOf(current); if (index != i) SoftwareGroups.Move(index, i); }
        }
        foreach (var id in Receivers.Keys.Except(source.Receivers.Keys).ToArray()) Receivers.Remove(id);
        foreach (var (id, options) in source.Receivers) Options(id).CopyFrom(options);
        foreach (var receiver in ManualReceivers.Where(r => !source.ManualReceivers.Contains(r)).ToArray()) ManualReceivers.Remove(receiver);
        for (var i = 0; i < source.ManualReceivers.Count; i++)
        {
            var receiver = source.ManualReceivers[i];
            var index = ManualReceivers.IndexOf(receiver);
            if (index < 0) ManualReceivers.Insert(i, receiver); else if (index != i) ManualReceivers.Move(index, i);
        }
    }
    public AppSettings Clone()
    {
        var clone = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
        clone.CaptureApplicationInstance = CaptureApplicationInstance;
        return clone;
    }
    public static readonly string[] Modes = ["realtime", "normal", "buffered", "custom", LatencyPolicy.Mode];
    public static readonly string[] SampleRates = ["44100", "48000"];
    public static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true, PropertyNameCaseInsensitive = true, IgnoreReadOnlyProperties = true };
}
public static class SettingsMerge
{
    // Three-way, field-level merge: untouched draft fields keep the newest live value.
    public static AppSettings Merge(AppSettings baseline, AppSettings draft, AppSettings current)
    {
        var original = JsonSerializer.SerializeToNode(baseline, AppSettings.JsonOptions)!;
        var edited = JsonSerializer.SerializeToNode(draft, AppSettings.JsonOptions)!;
        var latest = JsonSerializer.SerializeToNode(current, AppSettings.JsonOptions)!;
        var result = Patch(original, edited, latest)!.Deserialize<AppSettings>(AppSettings.JsonOptions)!;
        result.CaptureApplicationInstance = baseline.CaptureApplicationInstance != draft.CaptureApplicationInstance
            ? draft.CaptureApplicationInstance : current.CaptureApplicationInstance;
        if (!string.Equals(result.CaptureApplicationInstance?.Path, result.CaptureApplicationPath, StringComparison.OrdinalIgnoreCase)) result.CaptureApplicationInstance = null;
        return result;
    }
    public static bool Equal(AppSettings left, AppSettings right) => (left.CaptureMode != "application" && right.CaptureMode != "application" || left.CaptureApplicationInstance == right.CaptureApplicationInstance) && JsonNode.DeepEquals(JsonSerializer.SerializeToNode(left, AppSettings.JsonOptions), JsonSerializer.SerializeToNode(right, AppSettings.JsonOptions));
    private static JsonNode? Patch(JsonNode? original, JsonNode? edited, JsonNode? latest)
    {
        if (JsonNode.DeepEquals(original, edited)) return latest?.DeepClone();
        if (edited is JsonObject edit && original is JsonObject old)
        {
            var result = latest?.DeepClone() as JsonObject ?? (JsonObject)old.DeepClone();
            foreach (var key in old.Select(p => p.Key).Union(edit.Select(p => p.Key)))
            {
                if (JsonNode.DeepEquals(old[key], edit[key])) continue;
                if (!edit.ContainsKey(key)) { result.Remove(key); continue; }
                result[key] = Patch(old[key], edit[key], result[key]);
            }
            return result;
        }
        return edited?.DeepClone();
    }
}
