using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
namespace AirFlash.Core;

public enum PlaybackState { Idle, Connecting, Streaming, Standby, Pairing, Error, Preempted }
public enum SessionStartIntent { Manual, Automatic }
public sealed record StreamMetrics(double? CaptureToSendP95 = null, double? MaxQueueAge = null, long? Underruns = null, long? DroppedFrames = null, int? InputRate = null,
    long? Rebinds = null, long? SilentProbes = null, long? RebindStorms = null, string? InputFormat = null, bool? BitExact = null, long? Slips = null, double? SlipInterval = null)
{
    public ulong? PaddedFrames { get; init; }
    public ulong? FullyPaddedPackets { get; init; }
}
public sealed record SessionSnapshot(PlaybackState State, Receiver? Receiver = null, string Message = "", StreamMetrics? Metrics = null, int TargetLatency = 0, PlaybackDiagnostics? Diagnostics = null, int StreamRate = 0, DeviceVolumeState? DeviceVolume = null, IReadOnlyDictionary<string, DeviceVolumeState>? MemberVolumes = null)
{
    public bool IsActive => State is PlaybackState.Connecting or PlaybackState.Streaming or PlaybackState.Standby or PlaybackState.Pairing;
    internal long Generation { get; init; }
    public LatencyRuntime? Latency { get; init; }
    public int? PendingLatency { get; init; }
    public string ActionHint { get; init; } = "";
    public EngineNotice? CurrentFault { get; init; }
}
public sealed record SessionTiming(TimeSpan Connect, TimeSpan Read, TimeSpan Pin, TimeSpan Retry)
{
    public static SessionTiming Default { get; } = new(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(1));
}
public sealed class SessionController(IEngineFactory factory, IAudioService audio, Action<string>? log = null, SessionTiming? timing = null, Action<DesktopSessionRecord>? sessionRecords = null, TimeProvider? clock = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    // This intent changes synchronously on a user's command, even when the command is queued behind _serial.
    private long _explicitIntent;
    private bool _admissionClosed;
    public readonly record struct AutomaticRequest(long Generation, long ExplicitIntent);
    public AutomaticRequest CaptureAutomaticRequest() { lock (_sync) return new(_generation, _explicitIntent); }
    public void InvalidateAutomaticRequests() { lock (_sync) ++_explicitIntent; }
    // Quit can wait for a settings save. Close admission now, keeping Stop
    // available until the current worker and its audio cleanup are joined.
    public void BeginShutdown()
    {
        lock (_sync)
        {
            if (_admissionClosed) return;
            _admissionClosed = true;
            ++_explicitIntent;
        }
    }

    private long _soundGlowSequence;
    private bool _soundGlowSupported;
    private bool _playerArtworkSupported, _followPlayerArtwork;
    private long _artworkGeneration;
    private NowPlaying? _lastArtwork;
    public bool PlayerArtworkSupported { get { lock (_sync) return _playerArtworkSupported; } }
    public bool FollowPlayerArtwork { get { lock (_sync) return _followPlayerArtwork; } }
    public byte[]? CurrentArtworkJpeg { get { lock (_sync) return _lastArtwork is { HasSendableArtwork: true } track ? track.ArtworkJpeg : null; } }
    public long? PlayerArtworkGeneration { get { lock (_sync) return _followPlayerArtwork && _playerArtworkSupported && _snapshot.State == PlaybackState.Streaming ? _artworkGeneration : null; } }
    public string PlayerArtworkStatus
    {
        get
        {
            lock (_sync) return _lastArtwork is not { } track ? L.Get("Waiting for the current album cover.")
                : L.Format(track.HasSendableArtwork ? "Current cover: {0}" : "No cover available: {0}", track.Title);
        }
    }
    private readonly SemaphoreSlim _soundGlowWriter = new(1, 1);
    public bool SoundGlowSupported { get { lock (_sync) return _soundGlowSupported; } }
    public event Action<JsonElement>? SoundGlowFeedback;
    public Task SendSoundGlowTestAsync(string palette, CancellationToken cancellation = default)
    {
        if (palette is not ("metadata_only" or "red" or "blue" or "green"))
            throw new ArgumentException("Unknown test palette.", nameof(palette));
        return WriteSoundGlowAsync(palette, false, null, cancellation);
    }
    public Task SetFollowPlayerArtworkAsync(bool enabled, CancellationToken cancellation = default)
        => WriteSoundGlowAsync("player_artwork", enabled, null, cancellation);

    private async Task WriteSoundGlowAsync(string palette, bool follow, NowPlaying? sample, CancellationToken cancellation)
    {
        IEngineConnection connection; string session; CancellationToken lifetime; long epoch;
        lock (_sync)
        {
            if (sample is not null && !IsCurrentArtworkSample(sample)) return;
            if (palette == "player_artwork" && !follow && sample is null &&
                (!_playerArtworkSupported || _snapshot.State != PlaybackState.Streaming || _connection is null))
            {
                _followPlayerArtwork = false; _lastArtwork = null; ++_artworkGeneration;
                return;
            }
            if (_snapshot.State != PlaybackState.Streaming || _connection is null || _sessionId is null || _lifetime is null)
                throw new InvalidOperationException(L.Get("Start streaming before testing Sound Glow."));
            if (!_soundGlowSupported || (palette == "player_artwork" && !_playerArtworkSupported))
                throw new InvalidOperationException(L.Get("This audio engine does not support the Sound Glow experiment."));
            connection = _connection; session = _sessionId; lifetime = _lifetime.Token; epoch = _generation;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await _soundGlowWriter.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            long sequence;
            lock (_sync)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (epoch != _generation || !ReferenceEquals(connection, _connection) || _snapshot.State != PlaybackState.Streaming)
                    throw new InvalidOperationException(L.Get("Start streaming before testing Sound Glow."));
                if (sample is not null && (!IsCurrentArtworkSample(sample) ||
                    (_lastArtwork is { } last && (last.Title, last.Artist, last.Album, last.ArtworkJpeg) ==
                    (sample.Title, sample.Artist, sample.Album, sample.ArtworkJpeg)))) return;
                sequence = ++_soundGlowSequence;
            }
            object payload = new { sequence, palette };
            if (palette == "player_artwork")
            {
                var track = sample is { HasSendableArtwork: true }
                    ? new { title = sample.Title, artist = sample.Artist, album = sample.Album, jpeg = sample.ArtworkJpeg } : null;
                payload = new { sequence, palette, track };
            }
            await connection.SendAsync(session, "set_sound_glow", payload, timeout.Token).ConfigureAwait(false);
            lock (_sync)
            {
                if (epoch != _generation || !ReferenceEquals(connection, _connection)) return;
                if (sample is null) { _followPlayerArtwork = follow; ++_artworkGeneration; }
                _lastArtwork = sample;
            }
            log?.Invoke($"Sound Glow requested: sequence={sequence}; palette={palette}");
        }
        finally { _soundGlowWriter.Release(); }
    }
    private bool IsCurrentArtworkSample(NowPlaying sample) =>
        _followPlayerArtwork && _playerArtworkSupported && _snapshot.State == PlaybackState.Streaming
        && sample.ArtworkGeneration == _artworkGeneration && ReferenceEquals(_nowPlaying, sample);
    private readonly SemaphoreSlim _audioWriter = new(1, 1);
    private readonly SemaphoreSlim _diagnosticWriter = new(1, 1);
    private sealed record DiagnosticRequest(string Id, ICorrelatedEngineConnection Connection, string Session, long Owner,
        TaskCompletionSource<DiagnosticCapture?> Reply);
    private DiagnosticRequest? _diagnosticReply;
    private long? _diagnosticEpoch;
    private bool _diagnosticsSupported;
    private bool _diagnosticStreaming;
    private DiagnosticCapture? _lastDiagnostic;
    private NowPlaying? _nowPlaying;
    private readonly object _sync = new();
    private readonly SessionTiming _timing = timing ?? SessionTiming.Default;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly AdaptiveLatency _adaptive = new(clock ?? TimeProvider.System);
    // Q40: the companion record for the engine's session-summary.csv. Tests pass a
    // collector; production appends beside the engine file.
    private readonly Action<DesktopSessionRecord> _sessionRecords = sessionRecords ?? DesktopSessionLog.Append;
    private CancellationTokenSource? _lifetime;
    private Task? _work;
    private EngineShutdownException? _cleanupFailure;
    public bool NeedsCleanup => Volatile.Read(ref _cleanupFailure) is not null;
    private IEngineConnection? _connection;
    private string? _sessionId;
    private AppSettings _settings = new();
    private Receiver? _receiver;
    private Receiver? _discoveredReceiver;
    private long _generation;
    private bool _muted;
    private bool _transportStreaming;
    private bool _manualRecoveryRequired;
    public bool RequiresManualReconnect { get { lock (_sync) return _manualRecoveryRequired; } }
    private readonly SemaphoreSlim _equalizerWriter = new(1, 1);
    private EqualizerSettings? _equalizerPreview;
    private Guid? _equalizerOwner;
    private long _equalizerSequence;
    private CancellationTokenSource? _equalizerEdit;
    private Task? _equalizerEditTask;
    private bool _equalizerReady, _equalizerDisposed;
    private (bool Enabled, double Seconds)? _sentStandby;
    public event Action<string?>? EqualizerFeedback;
    /// <summary>Raised when a receiver sends a transport command back (its own
    /// buttons, or a remote pointed at it). The engine has already acknowledged it;
    /// acting on it is the desktop's job.</summary>
    public event Action<RemoteCommand>? RemoteCommandReceived;
    public Task PreviewEqualizerAsync(Guid owner, EqualizerSettings equalizer)
    {
        if (equalizer.Validate() is { } error) throw new ArgumentException(error, nameof(equalizer));
        lock (_sync)
        {
            if (_equalizerDisposed) return Task.CompletedTask;
            if (_equalizerOwner != owner) { _equalizerEdit?.Cancel(); _equalizerEdit = null; _equalizerEditTask = null; }
            _equalizerOwner = owner; _equalizerPreview = equalizer.Clone(); ++_equalizerSequence;
            if (_equalizerEdit is not null) return _equalizerEditTask!;
            _equalizerEdit = new();
            return _equalizerEditTask = PreviewEqualizerLoopAsync(_equalizerEdit);
        }
    }
    private async Task PreviewEqualizerLoopAsync(CancellationTokenSource edit)
    {
        var token = edit.Token;
        try
        {
            while (true)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
                long sequence;
                lock (_sync) sequence = _equalizerSequence;
                await SendEqualizerAsync(sequence, token).ConfigureAwait(false);
                lock (_sync)
                {
                    if (!ReferenceEquals(_equalizerEdit, edit)) return;
                    if (sequence != _equalizerSequence) continue;
                    _equalizerEdit = null; _equalizerEditTask = null; return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_sync) { if (ReferenceEquals(_equalizerEdit, edit)) { _equalizerEdit = null; _equalizerEditTask = null; } }
            edit.Dispose();
        }
    }
    public async Task ClearEqualizerPreviewAsync(Guid owner)
    {
        long sequence;
        lock (_sync)
        {
            if (_equalizerDisposed || _equalizerOwner != owner) return;
            _equalizerEdit?.Cancel(); _equalizerEdit = null; _equalizerEditTask = null;
            _equalizerOwner = null; _equalizerPreview = null; sequence = ++_equalizerSequence;
        }
        await SendEqualizerAsync(sequence, CancellationToken.None).ConfigureAwait(false);
    }
    private EqualizerSettings EffectiveEqualizer() { lock (_sync) return (_equalizerPreview ?? _settings.Equalizer).Clone(); }
    private async Task SendEqualizerAsync(long? expectedSequence = null, CancellationToken cancellation = default)
    {
        await _equalizerWriter.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            IEngineConnection? connection; string? session; EqualizerSettings equalizer; long sequence, epoch;
            lock (_sync)
            {
                if (_equalizerDisposed || !_equalizerReady || expectedSequence is { } expected && expected != _equalizerSequence) return;
                connection = _connection; session = _sessionId; epoch = _generation;
                equalizer = (_equalizerPreview ?? _settings.Equalizer).Clone(); sequence = _equalizerSequence;
                if (sequence == 0) sequence = ++_equalizerSequence;
            }
            if (connection is null || session is null) return;
            try { await connection.SendAsync(session, "set_equalizer", new { sequence, equalizer = equalizer.WireParameters() }, cancellation).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
            {
                lock (_sync) { if (epoch != _generation || sequence != _equalizerSequence) return; }
                log?.Invoke($"Equalizer update deferred: {error.Message}"); EqualizerFeedback?.Invoke(error.Message);
            }
        }
        finally { _equalizerWriter.Release(); }
    }
    private DeviceVolumeState _deviceVolume = new();
    private readonly Dictionary<string, DeviceVolumeState> _memberVolumes = [];
    private readonly Dictionary<string, string> _memberHosts = [];
    private long _volumeSequence;
    private CancellationTokenSource? _volumeEdit;
    public async Task SetDeviceVolumeAsync(string receiverId, int value)
    {
        if (Snapshot.Receiver?.IsSoftwareGroup == true)
        {
            await SetMemberVolumeAsync(receiverId, value).ConfigureAwait(false);
            return;
        }
        CancellationToken token;
        long sequence, epoch;
        lock (_sync)
        {
            if (_receiver?.Id != receiverId || !_deviceVolume.Available || _snapshot.State is not (PlaybackState.Streaming or PlaybackState.Standby)) return;
            _volumeEdit?.Cancel(); _volumeEdit?.Dispose();
            _volumeEdit = CancellationTokenSource.CreateLinkedTokenSource(_lifetime!.Token);
            token = _volumeEdit.Token; sequence = ++_volumeSequence; epoch = _generation;
            _deviceVolume = _deviceVolume.Begin(Math.Clamp(value, 0, 100), sequence);
        }
        PublishCurrent(epoch);
        try
        {
            await Task.Delay(200, token).ConfigureAwait(false);
            await _serial.WaitAsync(token).ConfigureAwait(false);
            try
            {
                IEngineConnection? connection; string? session;
                lock (_sync)
                {
                    if (epoch != _generation || sequence != _deviceVolume.Sequence) return;
                    connection = _connection; session = _sessionId;
                }
                if (connection is null || session is null) return;
                await connection.SendAsync(session, "set_device_volume", new { volume = Math.Clamp(value, 0, 100), sequence }, token).ConfigureAwait(false);
            }
            finally { _serial.Release(); }
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            lock (_sync)
            {
                if (epoch != _generation || sequence != _deviceVolume.Sequence || _deviceVolume.Target is null) return;
                _deviceVolume = _deviceVolume.Timeout();
            }
            PublishCurrent(epoch);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            lock (_sync)
            {
                if (epoch != _generation || sequence != _deviceVolume.Sequence) return;
                _deviceVolume = _deviceVolume.Timeout() with { Available = false };
            }
            log?.Invoke($"Device volume command failed: {error.Message}");
            PublishCurrent(epoch);
        }
    }
    private void PublishCurrent(long epoch)
    {
        // Hold the state lock through publication so an old state cannot replace stop/reconnect.
        lock (_sync) { if (epoch == _generation) Publish(epoch, _snapshot.State, _snapshot.Message); }
    }
    /// <summary>
    /// Device volume reads are accepted while an attempt is preparing or active,
    /// so a restored initial value racing the streaming event is not dropped.
    /// Writes stay limited to Streaming/Standby.
    /// </summary>
    private bool AcceptsVolumeReads() => Snapshot.State is PlaybackState.Connecting or PlaybackState.Streaming or PlaybackState.Standby;
    private PlaybackDiagnostics _diagnostics = new();
    // Periodic health sampling: every latency mode, not only adaptive. The
    // counters are compared with the previous minute to keep the advisory line
    // about what changed rather than about a lifetime total.
    private long _healthUptimeMs;
    private long _advisoryUptimeMs;
    private HealthSample? _previousHealth;
    private async Task SetMemberVolumeAsync(string memberId, int value)
    {
        long epoch, sequence; string host, session; IEngineConnection connection; CancellationToken token;
        lock (_sync)
        {
            if (_receiver?.IsSoftwareGroup != true || _snapshot.State is not (PlaybackState.Streaming or PlaybackState.Standby) || !_memberVolumes.TryGetValue(memberId, out var state) || !state.Available || !_memberHosts.TryGetValue(memberId, out host!) || _connection is null || _sessionId is null) return;
            epoch = _generation; sequence = ++_volumeSequence; connection = _connection; session = _sessionId; token = _lifetime!.Token;
            _memberVolumes[memberId] = state.Begin(Math.Clamp(value, 0, 100), sequence);
        }
        PublishCurrent(epoch);
        try
        {
            await Task.Delay(200, token).ConfigureAwait(false);
            lock (_sync) { if (epoch != _generation || _memberVolumes.GetValueOrDefault(memberId)?.Sequence != sequence) return; }
            await connection.SendAsync(session, "set_device_volume", new { host, volume = Math.Clamp(value, 0, 100), sequence }, token).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            lock (_sync) { if (epoch != _generation || _memberVolumes.GetValueOrDefault(memberId)?.Sequence != sequence || _memberVolumes[memberId].Target is null) return; _memberVolumes[memberId] = _memberVolumes[memberId].Timeout(); }
            PublishCurrent(epoch);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            log?.Invoke($"Member volume command failed: {error.Message}");
            lock (_sync) { if (epoch != _generation || !_memberVolumes.TryGetValue(memberId, out var state) || state.Sequence != sequence) return; _memberVolumes[memberId] = state.Timeout() with { Available = false }; }
            PublishCurrent(epoch);
        }
    }
    private readonly Dictionary<string, EngineNotice> _warnings = [];
    private SessionSnapshot _snapshot = new(PlaybackState.Idle);
    public SessionSnapshot Snapshot { get { lock (_sync) return _snapshot; } }
    public event Action<SessionSnapshot>? Changed;
    public bool Muted => _muted;
    private static ReceiverOptions ProfileOptions(Receiver receiver, Receiver member, AppSettings settings) => settings.ReadOptions(receiver.OptionsIdForPeer(member));
    private static object PeerProfile(Receiver receiver, Receiver member, AppSettings settings, ReceiverProfile? negotiated = null, int? adaptiveTarget = null)
    {
        var options = ProfileOptions(receiver, member, settings);
        return new { codec = options.Codec, transport = options.Transport, timing = options.Timing == "follow" ? "ptp" : options.Timing,
            follow_receiver_clock = options.Timing == "follow" || options.Timing == "auto" && member.FollowReceiverClock, features = member.Features,
            channel = receiver.IsSoftwareGroup ? member.Channel : "stereo", sync_offset_ms = receiver.IsSoftwareGroup ? member.SyncOffsetMs : 0,
            latency_ms = adaptiveTarget ?? InitialLatency(receiver, member, settings, negotiated) };
    }
    /// <summary>
    /// The last audible volume to restore for this peer. Single receivers and
    /// native stereo groups share one group-level value; software group members
    /// remember their own hardware volume.
    /// </summary>
    private static int? RememberedVolume(Receiver receiver, Receiver member, AppSettings settings)
    {
        var options = ProfileOptions(receiver, member, settings);
        return options.LastVolume is > 0 and var volume ? volume : null;
    }
    private static int InitialLatency(Receiver receiver, Receiver member, AppSettings settings, ReceiverProfile? negotiated)
    {
        var settingsId = receiver.OptionsIdForPeer(member);
        var options = settings.ReadOptions(settingsId);
        if ((options.LatencyMode ?? settings.LatencyMode) != LatencyPolicy.Mode)
            return settings.Latency(settingsId);
        if (negotiated is null)
        {
            return LatencyPolicy.For(receiver, options.Codec == "auto" ? null : options.Codec, options.Timing is not ("ntp")).Initial;
        }
        return LatencyPolicy.For(receiver, negotiated.SelectedCodec, negotiated.SelectedTiming is "ptp" or "follow").Initial;
    }
    private static Dictionary<string, string?> ConnectionFields(Receiver receiver, AppSettings settings)
    {
        var application = settings.CaptureMode == "application";
        return new()
        {
            ["receiver"] = JsonSerializer.Serialize(new { mode = receiver.IsSoftwareGroup ? (receiver.GroupMode.Length > 0 ? receiver.GroupMode : "software_stereo") : receiver.IsGroup ? "native_stereo" : "single",
                group = receiver.IsGroup && !receiver.IsSoftwareGroup ? receiver.StereoId : null,
                peers = receiver.Peers.OrderBy(m => m.Address, StringComparer.Ordinal).ThenBy(m => m.Port).Select(m => new { m.Address, m.Port, m.StereoId, leader = receiver.IsGroup && m.IsLeader }) }),
            ["capture"] = JsonSerializer.Serialize(new { settings.CaptureMode, endpoint = settings.EffectiveEndpoint,
                path = application ? settings.CaptureApplicationPath : null, process = application ? settings.CaptureApplicationInstance?.ProcessId : null,
                started = application ? settings.CaptureApplicationInstance?.StartedAt : null }),
            ["latency"] = settings.Latency(receiver).ToString(),
            ["force_latency"] = JsonSerializer.Serialize(receiver.Peers.OrderBy(m => m.Address, StringComparer.Ordinal).ThenBy(m => m.Port).Select(m => settings.ForcesLatency(receiver.OptionsIdForPeer(m)))),
            ["sample_rate"] = settings.SampleRate(receiver),
            ["profiles"] = JsonSerializer.Serialize(receiver.Peers.OrderBy(m => m.Address, StringComparer.Ordinal).ThenBy(m => m.Port).Select(m => PeerProfile(receiver, m, settings)))
        };
    }
    private static string[] ConnectionChanges(Receiver previous, AppSettings old, Receiver receiver, AppSettings settings)
    {
        var before = ConnectionFields(previous, old); var after = ConnectionFields(receiver, settings);
        return before.Keys.Where(key => before[key] != after[key]).ToArray();
    }
    private Receiver RestartReceiver(Receiver receiver, AppSettings settings)
    {
        var next = _discoveredReceiver is { Online: true, Complete: true } discovered && discovered.Id == receiver.Id ? discovered : receiver;
        return next.IsSoftwareGroup ? SoftwareStereo.Resolve(next.Members.Concat(settings.ManualReceivers.Select(m => new Receiver(m.Id, m.Name, m.Host, m.Port) { IsManual = true })), settings).First(g => g.Id == next.Id) : next;
    }
    public async Task StartAsync(Receiver receiver, AppSettings settings, SessionStartIntent intent = SessionStartIntent.Manual)
    {
        if (intent == SessionStartIntent.Automatic)
        {
            await TryStartAutomaticAsync(CaptureAutomaticRequest(), receiver, settings).ConfigureAwait(false);
            return;
        }
        InvalidateAutomaticRequests();
        ValidateStart(receiver, settings);
        await _serial.WaitAsync().ConfigureAwait(false);
        try { await StartLockedAsync(receiver, settings, null, "user_play", intent: intent).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    public async Task<bool> TryStartAutomaticAsync(AutomaticRequest request, Receiver receiver, AppSettings settings,
        Func<bool>? stillEligible = null)
    {
        if (!receiver.Online || !receiver.Complete) return false;
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (_admissionClosed || _generation != request.Generation || _snapshot.State is not (PlaybackState.Idle or PlaybackState.Error)
                    || NeedsCleanup || _manualRecoveryRequired || !CurrentRequest()) return false;
            }
            ValidateStart(receiver, settings);
            return await StartLockedAsync(receiver, settings, null, "automatic_play", automaticRequest: CurrentRequest).ConfigureAwait(false);
        }
        finally { _serial.Release(); }

        // Called under _sync; the policy callback reads only the application revision and pending count.
        bool CurrentRequest() => _explicitIntent == request.ExplicitIntent && (stillEligible?.Invoke() ?? true);
    }

    public async Task<bool> TryReconnectAsync(SessionSnapshot expected, long explicitIntent, Receiver receiver,
        AppSettings settings, Func<bool> stillEligible)
    {
        if (!receiver.Online || !receiver.Complete) return false;
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (!OwnsDiscoverySnapshot(expected) || !_manualRecoveryRequired || NeedsCleanup
                    || _snapshot.State is not (PlaybackState.Preempted or PlaybackState.Error) || !CurrentRequest()) return false;
            }
            ValidateStart(receiver, settings);
            return await StartLockedAsync(receiver, settings, null, "user_reconnect",
                intent: SessionStartIntent.Manual, automaticRequest: CurrentRequest).ConfigureAwait(false);
        }
        finally { _serial.Release(); }

        bool CurrentRequest() => _explicitIntent == explicitIntent && stillEligible();
    }

    private static void ValidateStart(Receiver receiver, AppSettings settings)
    {
        if (!receiver.Complete) throw new InvalidOperationException(receiver.GroupMode == "multi_room" ? L.Get("All multi-room members must be online.") : L.Get("Both stereo pair members must be online."));
        if (settings.Validate() is { } validation) throw new ArgumentException(validation, nameof(settings));
        if (LatencyPolicy.ForceConflict(settings, receiver) is { } conflict) throw new InvalidOperationException(conflict);
        if (receiver.IsSoftwareGroup)
        {
            var distinctCount = receiver.Peers.Select(m => Receiver.PhysicalKey(m.DeviceId, m.Address)).Distinct().Count();
            var expectedCount = receiver.GroupMode == "multi_room" ? receiver.Peers.Count() : 2;
            if (!receiver.Online || distinctCount != expectedCount || (receiver.GroupMode == "multi_room" && expectedCount < 2))
                throw new InvalidOperationException(receiver.GroupMode == "multi_room" ? L.Get("Multi-room groups require distinct independent receivers.") : L.Get("Stereo groups require two distinct independent receivers."));
        }
    }
    public async Task PairAsync(Receiver receiver, AppSettings settings, Func<Receiver, CancellationToken, Task<string?>> requestPin)
    {
        InvalidateAutomaticRequests();
        if (!receiver.Complete) throw new InvalidOperationException(receiver.GroupMode == "multi_room" ? L.Get("Wait until all multi-room members are online before pairing.") : L.Get("Wait until both stereo pair members are online before pairing."));
        await _serial.WaitAsync().ConfigureAwait(false);
        try { await StartLockedAsync(receiver, settings, requestPin, "user_pair", intent: SessionStartIntent.Manual).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }
    private async Task<bool> StartLockedAsync(Receiver receiver, AppSettings settings, Func<Receiver, CancellationToken, Task<string?>>? requestPin, string reason, string[]? changedFields = null, SessionStartIntent intent = SessionStartIntent.Automatic, Func<bool>? automaticRequest = null)
    {
        lock (_sync)
        {
            if (_admissionClosed || _manualRecoveryRequired && intent == SessionStartIntent.Automatic || automaticRequest?.Invoke() == false) return false;
        }
        EnsureMuteReady(settings);
        var recovery = intent == SessionStartIntent.Manual && automaticRequest is not null ? Snapshot : null;
        log?.Invoke($"Session start reason={reason}; changed_fields={string.Join(",", changedFields ?? [])}");
        await StopLockedAsync().ConfigureAwait(false);
        if (!MuteRecoveryAvailable(settings))
        {
            _receiver = null;
            Publish(_generation, PlaybackState.Idle);
            EnsureMuteReady(settings);
        }
        long epoch;
        CancellationTokenSource? lifetime = null;
        lock (_sync)
        {
            // Cleanup may have yielded to an explicit command or a change in candidate eligibility.
            if (_admissionClosed || automaticRequest?.Invoke() == false)
            {
                _receiver = recovery?.Receiver;
                epoch = _generation;
            }
            else
            {
                if (intent == SessionStartIntent.Manual) _manualRecoveryRequired = false;
                _settings = settings.Clone(); _receiver = receiver;
                epoch = ++_generation;
                _diagnostics = new(); _warnings.Clear(); _snapshot = new(PlaybackState.Idle); _lastDiagnostic = null; _adaptive.Reset();
                _lifetime = lifetime = new();
            }
        }
        if (lifetime is null)
        {
            // A rejected reconnect must leave the ownership failure available for another click.
            if (recovery is null) Publish(epoch, PlaybackState.Idle);
            else Publish(epoch, recovery.State, recovery.Message, failure: recovery.Diagnostics?.LastFault);
            return false;
        }
        var cancellation = lifetime.Token;
        Publish(epoch, requestPin is null ? PlaybackState.Connecting : PlaybackState.Pairing);
        _work = Task.Run(async () =>
        {
            try
            {
                if (requestPin is not null) await PairMembersAsync(receiver, requestPin, epoch, cancellation).ConfigureAwait(false);
                await RunStreamAsync(receiver, epoch, intent, cancellation).ConfigureAwait(false);
            }
            catch (PairCancelledException) { }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (EngineShutdownException error)
            {
                Volatile.Write(ref _cleanupFailure, error);
                if (RecordFailure(epoch, error) is { } notice) Publish(epoch, PlaybackState.Error, FailureMessage(receiver, notice), failure: notice);
                throw;
            }
            catch (Exception error) { if (RecordFailure(epoch, error) is { } notice) Publish(epoch, FailureState(notice), FailureMessage(receiver, notice), failure: notice); }
            finally { await RestoreAudioAsync().ConfigureAwait(false); }
        }, CancellationToken.None);
        return true;
    }
    public Task StopAsync() => StopCoreAsync(retryCleanup: true);
    public Task StopForRestartAsync() => StopCoreAsync(retryCleanup: false);
    private async Task StopCoreAsync(bool retryCleanup)
    {
        // A live command may hold _serial while waiting for the engine pipe.
        // Cancel the worker first so its disposal can interrupt that write.
        var retry = retryCleanup ? Volatile.Read(ref _cleanupFailure) : null;
        CancellationTokenSource? lifetime;
        lock (_sync) { ++_explicitIntent; lifetime = _lifetime; }
        if (lifetime is not null)
            try { await lifetime.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        await _serial.WaitAsync().ConfigureAwait(false);
        try { log?.Invoke("Session stop reason=user_stop"); await StopLockedAsync(retry).ConfigureAwait(false); _receiver = null; Publish(_generation, PlaybackState.Idle); }
        finally { _serial.Release(); }
    }
    private async Task StopLockedAsync(EngineShutdownException? retry = null)
    {
        // Only an explicit Stop can retry a failure that was known when it began.
        var cleanup = Volatile.Read(ref _cleanupFailure);
        if (cleanup is not null && !ReferenceEquals(cleanup, retry)) throw cleanup;
        lock (_sync) { ++_generation; _discoveredReceiver = null; _volumeEdit?.Cancel(); _volumeEdit?.Dispose(); _volumeEdit = null; _deviceVolume = new(); _memberVolumes.Clear(); _memberHosts.Clear(); }
        if (_lifetime is not null) await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_work is not null)
        {
            // The worker publishes the failure before its final mute restoration.
            // Join it before attempting disposal again, even if the retry also fails.
            try { await _work.ConfigureAwait(false); }
            catch (EngineShutdownException error) when (ReferenceEquals(error, cleanup)) { }
            catch (EngineShutdownException error)
            {
                // Joining the old worker advanced the generation. Its own publication
                // may have been discarded, leaving a cancelled Pair displayed as idle.
                if (RecordFailure(_generation, error) is { } notice)
                    Publish(_generation, PlaybackState.Error, FailureMessage(_receiver, notice), failure: notice);
                throw;
            }
            _work = null;
        }
        if (cleanup is not null)
        {
            await cleanup.Connection.DisposeAsync().ConfigureAwait(false);
            Volatile.Write(ref _cleanupFailure, null);
        }
        _lifetime?.Dispose(); _lifetime = null;
        await RestoreAudioAsync().ConfigureAwait(false);
    }
    public async Task UpdateSettingsAsync(AppSettings settings)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            if (NeedsCleanup) return;
            var old = _settings;
            if (_receiver is { IsSoftwareGroup: true } group && settings.SoftwareGroups.All(g => g.Id != group.Id))
            { await StopLockedAsync().ConfigureAwait(false); _receiver = null; _settings = settings.Clone(); Publish(_generation, PlaybackState.Idle); return; }
            var previous = _receiver;
            var next = previous;
            if (previous is { IsSoftwareGroup: true } software)
            {
                var catalog = software.Members.Concat(settings.ManualReceivers.Select(m => new Receiver(m.Id, m.Name, m.Host, m.Port) { IsManual = true }));
                var resolved = SoftwareStereo.Resolve(catalog, settings).First(g => g.Id == software.Id);
                if (!resolved.Complete || !resolved.Online)
                {
                    await StopLockedAsync().ConfigureAwait(false); _receiver = null; _settings = settings.Clone();
                    Publish(_generation, PlaybackState.Error, L.Get("Stereo groups require two distinct independent receivers.")); return;
                }
                next = resolved;
            }
            if (next is { } receiver && Snapshot.IsActive && Snapshot.State != PlaybackState.Pairing && ConnectionChanges(previous ?? receiver, old, receiver, settings) is { Length: > 0 } changes)
                await StartLockedAsync(RestartReceiver(receiver, settings), settings, null, "settings_change", changes).ConfigureAwait(false);
            else
            {
                lock (_sync) { _receiver = next; _settings = settings.Clone(); ++_equalizerSequence; }
                await ApplyLocalMuteAsync().ConfigureAwait(false);
                await SendGainAsync().ConfigureAwait(false);
                await SendStandbyAsync().ConfigureAwait(false);
                await SendEqualizerAsync().ConfigureAwait(false);
            }
        }
        finally { _serial.Release(); }
    }
    public async Task UpdateReceiverAsync(Receiver receiver, AppSettings settings)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            if (NeedsCleanup || _receiver is not { } previous) return;
            if (Snapshot.IsActive && Snapshot.State != PlaybackState.Pairing && ConnectionChanges(previous, _settings, receiver, settings) is { Length: > 0 } changes)
                await StartLockedAsync(receiver, settings, null, "settings_change", changes).ConfigureAwait(false);
            else
            {
                lock (_sync)
                {
                    RemapReceiverIdentities(previous, receiver);
                    _receiver = receiver; _settings = settings.Clone();
                }
                await SendStandbyAsync().ConfigureAwait(false);
                PublishCurrent(_generation);
            }
        }
        finally { _serial.Release(); }
    }
    private bool OwnsDiscoverySnapshot(SessionSnapshot expected) => !NeedsCleanup && expected.Generation == _generation && expected.Receiver?.Id == _receiver?.Id
        && _receiver is not null && _snapshot.State is not (PlaybackState.Idle or PlaybackState.Pairing);
    private void RemapReceiverIdentities(Receiver previous, Receiver receiver)
    {
        var identities = previous.Peers.Select(old => (Old: old, Current: receiver.Peers.FirstOrDefault(p => p.Address == old.Address && p.Port == old.Port)))
            .Where(p => p.Current is not null && p.Current.Id != p.Old.Id).ToDictionary(p => p.Old.Id, p => p.Current!.Id);
        if (identities.Count > 0 && _diagnostics.Negotiated is { } negotiated)
            _diagnostics = _diagnostics with { Negotiated = negotiated.Select(item =>
            {
                if (!identities.TryGetValue(item.Text("receiver_id"), out var id)) return item;
                var fields = item.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
                fields["receiver_id"] = JsonSerializer.SerializeToElement(id);
                return JsonSerializer.SerializeToElement(fields);
            }).ToArray() };

        if (!previous.IsSoftwareGroup || !receiver.IsSoftwareGroup) return;
        foreach (var member in receiver.Peers)
        {
            var old = previous.Peers.FirstOrDefault(m => m.Address == member.Address && m.Port == member.Port);
            if (old is null || old.Id == member.Id) continue;
            if (_memberHosts.Remove(old.Id, out var host)) _memberHosts[member.Id] = host;
            if (_memberVolumes.Remove(old.Id, out var state)) _memberVolumes[member.Id] = state.Target is null ? state : state.Timeout();
        }
    }
    // Browsing describes a future connection. It cannot reconfigure a working transport.
    public async Task RefreshReceiverAsync(Receiver receiver, SessionSnapshot expected, IReadOnlyDictionary<string, string> migrations)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (!OwnsDiscoverySnapshot(expected) || _receiver is not { } previous || receiver.IsSoftwareGroup != previous.IsSoftwareGroup
                    || receiver.IsGroup != previous.IsGroup || receiver.Id != migrations.GetValueOrDefault(previous.Id, previous.Id)) return;
                var settings = _settings.Clone();
                ReceiverCatalog.ApplyMigrations(settings, migrations, previous.Id);
                var expectedDistinct = receiver.GroupMode == "multi_room" ? receiver.Peers.Count() : 2;
                if (receiver.Online && receiver.Complete && (!receiver.IsSoftwareGroup || receiver.Peers.Select(m => Receiver.PhysicalKey(m.DeviceId, m.Address)).Distinct().Count() == expectedDistinct
                    && receiver.Peers.Select(m => m.Address).Distinct(StringComparer.OrdinalIgnoreCase).Count() == expectedDistinct)) _discoveredReceiver = receiver;
                Receiver Identity(Receiver active, Receiver discovered) => active with { Id = discovered.Id, Name = discovered.Name, DeviceId = discovered.DeviceId,
                    Model = discovered.Model, GroupName = discovered.GroupName, Aliases = discovered.Aliases };
                var retained = Identity(previous, receiver);
                if (previous.IsGroup)
                    retained = retained with { Members = previous.Members.Select(member =>
                    {
                        var id = migrations.GetValueOrDefault(member.Id, member.Id);
                        var found = receiver.Members.FirstOrDefault(m => m.Id == id || m.Address == member.Address && m.Port == member.Port);
                        return found is null ? member : Identity(member, found);
                    }).ToArray() };
                RemapReceiverIdentities(previous, retained);
                var changes = ConnectionChanges(previous, _settings, receiver, settings);
                if (changes.Length > 0) log?.Invoke($"Discovery refresh retained transport; changed_fields={string.Join(",", changes)}");
                _receiver = retained; _settings = settings;
                PublishCurrent(_generation);
            }
        }
        finally { _serial.Release(); }
    }
    public async Task<bool> StopForDiscoveryConflictAsync(SessionSnapshot expected)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_sync) { if (!OwnsDiscoverySnapshot(expected) || _receiver?.IsSoftwareGroup != true) return false; }
            log?.Invoke("Session stop reason=discovery_topology_conflict");
            await StopLockedAsync().ConfigureAwait(false); _receiver = null; Publish(_generation, PlaybackState.Idle);
            return true;
        }
        finally { _serial.Release(); }
    }
    public async Task SetMutedAsync(bool muted)
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try { _muted = muted; await SendGainAsync().ConfigureAwait(false); }
        finally { _serial.Release(); }
    }
    private static object StandbyParameters(AppSettings settings, string receiverId) => new { enabled = settings.StandbyEnabled, silence_seconds = settings.ReadOptions(receiverId).StandbySeconds ?? settings.StandbySilenceSeconds };
    private async Task SendStandbyAsync()
    {
        await _equalizerWriter.WaitAsync().ConfigureAwait(false);
        try
        {
            IEngineConnection? connection; string? session; (bool Enabled, double Seconds) policy;
            lock (_sync)
            {
                if (!_equalizerReady || _receiver is null) return;
                connection = _connection; session = _sessionId;
                policy = (_settings.StandbyEnabled, _settings.ReadOptions(_receiver.Id).StandbySeconds ?? _settings.StandbySilenceSeconds);
                if (_sentStandby == policy) return;
            }
            if (connection is null || session is null || Snapshot.State == PlaybackState.Pairing) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await connection.SendAsync(session, "set_standby", new { enabled = policy.Enabled, silence_seconds = policy.Seconds }, timeout.Token).ConfigureAwait(false);
            lock (_sync) { if (ReferenceEquals(_connection, connection) && _sessionId == session) _sentStandby = policy; }
        }
        finally { _equalizerWriter.Release(); }
    }
    private double Gain(Receiver receiver) => _muted ? 0 : _settings.Gain(_receiver?.Id ?? receiver.Id);
    /// <summary>
    /// One line that spells out every stage the audio passes through, so a
    /// quality report can be written from the desktop log alone.
    /// </summary>
    private string ChainLine(StreamMetrics metrics, int rate)
    {
        var negotiated = _diagnostics.Negotiated is { Count: > 0 } list
            ? $"{list[0].Text("codec", "auto")}/{list[0].Text("transport", "auto")}"
            : "auto";
        var path = metrics.BitExact == true ? "bit-exact" : "resample";
        var dither = metrics.BitExact == true ? "no dither" : "tpdf dither";
        var equalizer = _settings.Equalizer.Enabled ? "eq on" : "eq off";
        var gain = _receiver is null ? "1.00" : $"{Gain(_receiver):0.00}";
        return $"Audio chain: {metrics.InputFormat ?? "unknown"} -> {path} ({dither}) -> {negotiated} {rate} Hz -> gain {gain} -> {equalizer} -> slips {metrics.Slips ?? 0}";
    }
    private async Task SendGainAsync()
    {
        IEngineConnection? connection; string? session;
        lock (_sync) { connection = _connection; session = _sessionId; }
        if (connection is null || session is null || _receiver is null || Snapshot.State == PlaybackState.Pairing) return;
        try { await connection.SendAsync(session, "set_gain", new { gain = Gain(_receiver) }, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { log?.Invoke(L.Format("Volume command deferred to the next session: {0}", error.Message)); }
    }
    public void ClearNowPlaying()
    {
        lock (_sync) _nowPlaying = null;
    }

    /// <summary>Forward Now Playing to the engine, which turns it into the
    /// receiver's `SET_PARAMETER` progress and DMAP tag payloads.</summary>
    public Task PublishNowPlayingAsync(NowPlaying? now, CancellationToken cancellation = default)
    {
        if (now is null || now.IsEmpty)
        {
            ClearNowPlaying();
            return Task.CompletedTask;
        }
        IEngineConnection? connection;
        string? session;
        lock (_sync)
        {
            _nowPlaying = now;
            connection = _connection;
            session = _sessionId;
        }
        return connection is null || session is null ? Task.CompletedTask
            : SendCurrentNowPlayingAsync(connection, session, now, cancellation);
    }

    private async Task SendCurrentNowPlayingAsync(IEngineConnection connection, string session,
        NowPlaying? sample, CancellationToken cancellation)
    {
        NowPlaying now;
        lock (_sync)
        {
            if (!ReferenceEquals(connection, _connection) || session != _sessionId ||
                _snapshot.State is not (PlaybackState.Streaming or PlaybackState.Standby) ||
                _nowPlaying is not { } current || sample is not null && !ReferenceEquals(sample, current)) return;
            now = current;
        }
        try
        {
            await connection.SendAsync(session, "set_now_playing", new
            {
                title = now.Title, artist = now.Artist, album = now.Album, genre = now.Genre,
                duration_ms = now.DurationMs, position_ms = now.PositionMs, playing = now.Playing
            }, cancellation).ConfigureAwait(false);
            if (now.ArtworkGeneration.HasValue)
                await WriteSoundGlowAsync("player_artwork", true, now, cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            log?.Invoke(L.Format("Now Playing deferred to the next session: {0}", error.Message));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (OperationCanceledException) { log?.Invoke("Player artwork update deferred."); }
    }
    public async Task<JsonElement?> DiagnosticSnapshotAsync(CancellationToken cancellation = default)
        => (await CaptureDiagnosticsAsync(cancellation).ConfigureAwait(false)).Summary;

    internal async Task<DiagnosticCapture> CaptureDiagnosticsAsync(CancellationToken cancellation = default)
    {
        await _diagnosticWriter.WaitAsync(cancellation).ConfigureAwait(false);
        DiagnosticRequest? request = null;
        DiagnosticCapture fallback = new(null, null);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            lock (_sync)
            {
                if (!_snapshot.IsActive && _lastDiagnostic is { } cached) return cached;
                fallback = new(null, FreezeCounterHistoryLocked());
                if (!_diagnosticStreaming || !_diagnosticsSupported || _connection is not ICorrelatedEngineConnection connection
                    || _sessionId is not { } session || !_transportStreaming || _snapshot.State != PlaybackState.Streaming)
                    return fallback;
                request = _diagnosticReply = new(Guid.NewGuid().ToString("N"), connection, session, _generation,
                    new(TaskCreationOptions.RunContinuationsAsynchronously));
            }
            await request.Connection.SendCorrelatedAsync(request.Id, request.Session, "diag_summary", null, timeout.Token).ConfigureAwait(false);
            var reply = await request.Reply.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            lock (_sync)
            {
                if (reply?.Summary is not { } item || timeout.IsCancellationRequested || !DiagnosticRequestCurrentLocked(request)
                    || !DiagnosticEpochMatchesLocked(item)) return fallback;
                _lastDiagnostic = reply;
                return reply;
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            return fallback;
        }
        finally
        {
            lock (_sync) { if (ReferenceEquals(_diagnosticReply, request)) _diagnosticReply = null; }
            _diagnosticWriter.Release();
        }
    }

    private IReadOnlyList<PlaybackCounterDelta>? FreezeCounterHistoryLocked() =>
        _diagnostics.CounterDeltaHistory?.Select(report => report with
        {
            Counters = report.Counters is null ? null : new Dictionary<string, ulong>(report.Counters),
            Members = report.Members?.Select(member => new MemberCounterDelta(member.Member,
                new Dictionary<string, ulong>(member.Counters))).ToArray()
        }).ToArray();

    private bool DiagnosticRequestCurrentLocked(DiagnosticRequest request) =>
        ReferenceEquals(_diagnosticReply, request) && _generation == request.Owner
        && ReferenceEquals(_connection, request.Connection) && _sessionId == request.Session
        && _diagnosticStreaming && _transportStreaming && _snapshot.State == PlaybackState.Streaming && _lifetime?.IsCancellationRequested == false;

    private bool DiagnosticEpochMatchesLocked(JsonElement item)
    {
        if (!item.TryGetProperty("session", out var summary) || summary.ValueKind != JsonValueKind.Object) return false;
        var epoch = summary.Integer("session_epoch");
        if (summary.TryGetProperty("session_epoch", out var value) && value.ValueKind != JsonValueKind.Null && epoch is not > 0) return false;
        return _diagnosticEpoch is null || epoch == _diagnosticEpoch;
    }

    private void EndDiagnosticRequestLocked()
    {
        _diagnosticReply?.Reply.TrySetResult(null);
        _diagnosticReply = null;
        _diagnosticEpoch = null;
    }

    private void ObserveDiagnosticEpochLocked(long? epoch)
    {
        if (epoch is not > 0 || epoch == _diagnosticEpoch || epoch < _diagnosticEpoch) return;
        if (_diagnosticEpoch is not null) EndDiagnosticRequestLocked();
        _diagnosticEpoch = epoch;
        _lastDiagnostic = null;
    }
    private int _adaptiveBase;
    private int _adaptiveInitial;
    private bool _confirmedLeadSupported;
    private async Task CheckAdaptiveAsync(IEngineConnection connection, string session, long epoch, CancellationToken cancellation)
    {
        AdaptiveAction? action;
        lock (_sync)
        {
            if (epoch != _generation || !ReferenceEquals(_connection, connection) || AdaptivePlan() is not { } plan) return;
            action = _adaptive.Evaluate(plan, _confirmedLeadSupported);
        }
        if (action is null) return;
        if (action.Rebuild) throw new AdaptiveRebuild(action.Target, action.Reason);
        log?.Invoke($"Adaptive latency requested: session={session}; stream_epoch={action.SessionEpoch}; sequence={action.Sequence}; target_ms={action.Target}; extra_ms={action.ExtraMs}; reason={action.Reason}");
        PublishCurrent(epoch);
        using var timeout = new CancellationTokenSource(AdaptiveLatency.ConfirmationTimeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
        try { await connection.SendAsync(session, "set_lead", new { ms = action.ExtraMs, sequence = action.Sequence, session_epoch = action.SessionEpoch }, linked.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException || error is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            lock (_sync)
            {
                _adaptive.Reject(action.Sequence, action.SessionEpoch, error.Message);
                if (AdaptivePlan() is { } plan) _adaptive.Evaluate(plan, _confirmedLeadSupported);
            }
            throw new AdaptiveRebuild(action.Target, "lead command failed: " + error.Message);
        }
    }
    private void AcceptLatency(JsonElement item)
    {
        if (LatencyRuntime.Parse(item) is not { } runtime) return;
        bool confirmed;
        lock (_sync) confirmed = _adaptive.Accept(runtime);
        if (confirmed) log?.Invoke($"Adaptive latency applied: stream_epoch={runtime.SessionEpoch}; sequence={runtime.Sequence}; baseline_ms={runtime.BaselineMs}; extra_ms={runtime.ExtraMs}; effective_ms={runtime.EffectiveMs}; ceiling_ms={runtime.CeilingMs}; observation_seconds=10");
    }
    private LatencyPolicy.Plan? AdaptivePlan()
    {
        lock (_sync)
        {
            if (_receiver is not { } receiver || _snapshot.State != PlaybackState.Streaming || LatencyPolicy.Forced(_settings, receiver)) return null;
            var targets = receiver.IsSoftwareGroup ? receiver.Peers : [receiver];
            if (targets.Any(r => (_settings.ReadOptions(r.Id).LatencyMode ?? _settings.LatencyMode) != LatencyPolicy.Mode)) return null;
            var negotiated = _diagnostics.Negotiated ?? [];
            if (negotiated.Count == 0 || negotiated.Any(n => n.Text("transport") == "buffered")) return null;
            return LatencyPolicy.For(receiver, negotiated[0].Text("codec"), negotiated[0].Text("timing") == "ptp");
        }
    }
    private static bool UsesAdaptive(AppSettings settings, Receiver receiver) => !LatencyPolicy.Forced(settings, receiver)
        && receiver.LatencySettingsIds.All(id => (settings.ReadOptions(id).LatencyMode ?? settings.LatencyMode) == LatencyPolicy.Mode);
    // An admitted worker can open more than one process (pairing or retry).
    // Serialize admission with Quit, without holding the lock during process startup.
    private bool EndIfShuttingDown(long epoch)
    {
        lock (_sync)
        {
            if (epoch != _generation) return true;
            if (!_admissionClosed) return false;
            _receiver = null;
        }
        Publish(epoch, PlaybackState.Idle);
        return true;
    }
    private async Task RunStreamAsync(Receiver receiver, long epoch, SessionStartIntent intent, CancellationToken cancellation)
    {
        var attempts = 0;
        var counterHistory = new PlaybackCounterHistory();
        var diagnosticAttempt = 0;
        var recoveryHealth = new RecoveryHealth(_clock);
        // Q43 companion record: how many reconnects this playback run had already
        // done when the next attempt started, and the whole fault story (first,
        // count and the compact sequence) instead of only the latest reason.
        var reconnects = 0;
        var transportFaults = new List<string>();
        EngineNotice? retryFault = null;
        var hasStreamed = false;
        // Only a fresh automatic start (settings rebuild or discovery) may
        // wait for a recent TEARDOWN. Never grant a wait to a transport retry.
        var requestReleaseWait = intent == SessionStartIntent.Automatic;
        while (!cancellation.IsCancellationRequested)
        {
            if (EndIfShuttingDown(epoch)) return;
            // A new process must not replace a mute obligation left by cleanup.
            EnsureMuteReady(_settings);
            var attemptIntent = intent;
            var waitForRelease = requestReleaseWait;
            requestReleaseWait = false;
            intent = SessionStartIntent.Automatic;
            lock (_sync)
            {
                if (epoch != _generation || _receiver is null) return;
                EndDiagnosticRequestLocked();
                _diagnosticStreaming = false;
                _diagnosticsSupported = false;
                _lastDiagnostic = null;
                if (attempts > 0) _receiver = RestartReceiver(_receiver, _settings);
                receiver = _receiver;
            }
            var startedAt = 0L;
            try
            {
                var settings = _settings;
                if (LatencyPolicy.ForceConflict(settings, receiver) is { } conflict)
                    throw new EngineFailure(new("forced_latency_conflict", "", "setup", conflict, false));
                var forceLatency = LatencyPolicy.Forced(settings, receiver);
                // Use one endpoint snapshot for capability negotiation and start, even if DNS changes during hello.
                var resolvedPeers = new List<Receiver>();
                string? volumeHost = null;
                var hosts = new Dictionary<string, string>();
                foreach (var member in receiver.Peers.OrderByDescending(p => p.IsLeader))
                {
                    var host = await ResolveAsync(member.Address, cancellation).ConfigureAwait(false);
                    volumeHost ??= host;
                    hosts[member.Id] = host;
                    resolvedPeers.Add(member with { Address = host });
                }
                if (EndIfShuttingDown(epoch)) return;
                await using var connection = factory.Open();
                ++diagnosticAttempt;
                counterHistory.End();
                recoveryHealth.BeginAttempt(hosts.Values);
                var session = Guid.NewGuid().ToString("N");
                SetConnection(connection, session);
                lock (_sync) _adaptive.BeginAttempt(_settings.Latency(receiver));
                try
                {
                    lock (_sync) { if (epoch == _generation) { _diagnostics = _diagnostics with { Transport = null, Warnings = [], Negotiated = [], ClockStatus = null }; _warnings.Clear(); _deviceVolume = new(); _memberVolumes.Clear(); _memberHosts.Clear(); foreach (var member in receiver.Members) _memberHosts[member.Id] = member.IsGroup ? member.Id : hosts[member.Id]; _volumeEdit?.Cancel(); _snapshot = _snapshot with { Metrics = null }; } }
                    Publish(epoch, PlaybackState.Connecting, retryFault is not null ? L.Format("Reconnecting ({0}/{1})", attempts, settings.MaxReconnectAttempts) : L.Get("Connecting…"), failure: retryFault);
                    var deadline = DateTime.UtcNow + _timing.Connect;
                    await connection.SendAsync(session, "hello", null, cancellation).ConfigureAwait(false);
                    var hello = await ReadEventAsync(connection, session, _timing.Connect, cancellation).ConfigureAwait(false);
                    lock (_sync)
                    {
                        if (epoch == _generation)
                        {
                            _soundGlowSupported = EngineHandshake.HasCapability(hello, "sound_glow_test");
                            _diagnosticsSupported = EngineHandshake.HasCapability(hello, "diagnostics");
                            _playerArtworkSupported = EngineHandshake.HasCapability(hello, "player_artwork");
                        }
                    }
                    _confirmedLeadSupported = EngineHandshake.HasCapability(hello, "adaptive_lead_v2");
                    EngineHandshake.RequireStreamingCapabilities(hello);
                    EngineHandshake.RequireCapabilities(hello, "standby_release");
                    var restoreVolume = EngineHandshake.HasCapability(hello, "initial_volume");
                    if (!EngineHandshake.HasCapability(hello, "receiver_ownership_guard"))
                        throw new EngineFailure(new("ownership_guard_required", "", "ipc", L.Get("Incompatible engine protocol version."), false));
                    waitForRelease &= EngineHandshake.HasCapability(hello, "receiver_release_wait");
                    if (forceLatency && !EngineHandshake.HasCapability(hello, "forced_latency"))
                        throw new EngineFailure(new("forced_latency_unsupported", "", "setup", L.Get("This audio engine does not support forced latency. Update the engine or turn off forced latency."), false));
                    if (settings.CaptureMode == "application") EngineHandshake.RequireCapabilities(hello, "application_capture");
                    if (receiver.IsSoftwareGroup) EngineHandshake.RequireCapabilities(hello, "member_volume");
                    if (receiver.IsSoftwareGroup && receiver.GroupMode == "multi_room") EngineHandshake.RequireCapabilities(hello, "multi_room");
                    var capabilities = await ReceiverCapabilityCatalog.QueryPeersAsync(connection, session, hello, resolvedPeers, cancellation).ConfigureAwait(false);
                    var selected = capabilities.Select(id => ProfileOptions(receiver, resolvedPeers.Single(p => p.Id == id), settings), settings.SampleRate(receiver));
                    if (capabilities.Members.Count > 0 && selected.Count == 0) throw new InvalidOperationException(L.Get("The receiver does not support this stream profile. Choose Automatic or a supported option in Receivers."));
                    var sampleRate = selected.FirstOrDefault()?.Profile.SampleRate ?? (int.TryParse(settings.SampleRate(receiver), out var explicitRate) ? explicitRate : 44100);
                    var peers = new List<object>();
                    _adaptiveInitial = resolvedPeers.Max(member => InitialLatency(receiver, member, settings, selected.FirstOrDefault(s => s.ReceiverId == member.Id)?.Profile));
                    var adaptiveMode = UsesAdaptive(settings, receiver);
                    _adaptiveBase = adaptiveMode ? Math.Max(_adaptiveInitial, _adaptive.RecoveryTarget ?? 0) : _adaptiveInitial;
                    lock (_sync) _adaptive.BeginAttempt(_adaptiveBase);
                    foreach (var member in resolvedPeers)
                    {
                        var peer = new Dictionary<string, object?>
                        {
                            ["receiver_id"] = member.Id, ["host"] = member.Address, ["port"] = member.Port,
                            ["codecs"] = member.Codecs.Select(x => (int)x).ToArray(),
                            ["profile"] = PeerProfile(receiver, member, settings, selected.FirstOrDefault(s => s.ReceiverId == member.Id)?.Profile, adaptiveMode ? _adaptiveBase : null)
                        };
                        // Only send the field when the engine understands it, so an
                        // older engine keeps reading the receiver's own volume.
                        if (receiver.GroupMode == "multi_room" && member.StereoId.Length > 0) peer["group_id"] = member.StereoId;
                        if (restoreVolume && RememberedVolume(receiver, member, settings) is { } volume) peer["volume"] = volume;
                        peers.Add(peer);
                    }
                    await _equalizerWriter.WaitAsync(cancellation).ConfigureAwait(false);
                    try
                    {
                        var groupMode = receiver.IsSoftwareGroup ? (receiver.GroupMode.Length > 0 ? receiver.GroupMode : "software_stereo") : receiver.IsGroup ? "native_stereo" : "single";
                        var startParameters = JsonSerializer.SerializeToNode(new { peers, group_mode = groupMode, group_id = receiver.IsGroup && !receiver.IsSoftwareGroup ? receiver.StereoId : null, source = settings.CaptureMode == "application" ? "application" : "loopback", capture_application_path = settings.CaptureMode == "application" ? settings.CaptureApplicationPath : null, capture_process_id = settings.CaptureMode == "application" ? settings.CaptureApplicationInstance?.ProcessId : null, capture_process_started_at = settings.CaptureMode == "application" ? settings.CaptureApplicationInstance?.StartedAt : null, standby = StandbyParameters(settings, receiver.Id), duration_ms = 0, latency_ms = _adaptiveBase, gain = Gain(receiver), timing = "ptp", capture_endpoint = settings.EffectiveEndpoint, sample_rate = sampleRate, bit_exact = settings.BitExactPassthrough, equalizer = EffectiveEqualizer().WireParameters() })!.AsObject();
                        if (forceLatency) startParameters["force_latency"] = true;
                        startParameters["intent"] = attemptIntent == SessionStartIntent.Manual ? "manual" : "automatic";
                        if (waitForRelease) startParameters["wait_for_release"] = true;
                        if (adaptiveMode && _confirmedLeadSupported)
                        {
                            startParameters["adaptive_latency"] = true;
                            startParameters["adaptive_initial_latency_ms"] = _adaptiveInitial;
                        }
                        await connection.SendAsync(session, "start", startParameters, cancellation).ConfigureAwait(false);
                        lock (_sync) { if (epoch == _generation) _snapshot = _snapshot with { StreamRate = sampleRate }; }
                        lock (_sync) { if (epoch == _generation && ReferenceEquals(_connection, connection)) _equalizerReady = true; }
                    }
                    finally { _equalizerWriter.Release(); }
                    await SendStandbyAsync().ConfigureAwait(false);
                    await SendEqualizerAsync(cancellation: cancellation).ConfigureAwait(false);
                    while (true)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        await CheckAdaptiveAsync(connection, session, epoch, cancellation).ConfigureAwait(false);
                        var wait = startedAt == 0 ? deadline - DateTime.UtcNow : _timing.Read;
                        // System timers can wake before the monotonic deadline.
                        // Recheck a lead deadline after waking instead of turning
                        // a missing acknowledgement into a generic read fault.
                        var waitingForLead = false;
                        if (_adaptive.ConfirmationRemaining is { } remaining && remaining < wait)
                        {
                            waitingForLead = true;
                            wait = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
                        }
                        if (wait <= TimeSpan.Zero) throw new TimeoutException(L.Get("Timed out connecting to the audio device."));
                        JsonElement item;
                        try { item = await ReadEventAsync(connection, session, wait, cancellation).ConfigureAwait(false); }
                        catch (TimeoutException) when (waitingForLead)
                        {
                            await CheckAdaptiveAsync(connection, session, epoch, cancellation).ConfigureAwait(false);
                            continue;
                        }
                        var kind = item.Text("event");
                        if (kind.StartsWith("sound_glow_", StringComparison.Ordinal))
                        {
                            lock (_sync)
                            {
                                if (epoch != _generation || item.Integer("sequence") is { } sequence && sequence != _soundGlowSequence) continue;
                            }
                            log?.Invoke("Sound Glow: " + item.GetRawText());
                            SoundGlowFeedback?.Invoke(item.Clone());
                            continue;
                        }
                        if (kind == "error") throw new EngineFailure(EngineNotice.Parse(item));
                        if (kind == "stopped") throw new IOException(L.Get("The audio session ended unexpectedly."));
                        if (kind == "diag_summary")
                        {
                            lock (_sync)
                            {
                                if (_diagnosticReply is { } pending && DiagnosticRequestCurrentLocked(pending)
                                    && item.Text("id") == pending.Id)
                                    pending.Reply.TrySetResult(DiagnosticEpochMatchesLocked(item)
                                        ? new(item.Clone(), FreezeCounterHistoryLocked()) : null);
                            }
                        }
                        if (kind == "streaming" || kind == "transport_metrics" && startedAt != 0)
                        {
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                if (kind == "streaming") _diagnosticStreaming = true;
                                if (_diagnosticStreaming) ObserveDiagnosticEpochLocked(item.Integer("session_epoch"));
                            }
                        }
                        else if (kind is "standby" or "resuming")
                        {
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                _diagnosticStreaming = false;
                                EndDiagnosticRequestLocked();
                                _lastDiagnostic = null;
                            }
                        }
                        if (kind == "negotiated")
                        {
                            lock (_sync) { if (epoch != _generation) continue; _diagnostics = _diagnostics with { Negotiated = (_diagnostics.Negotiated ?? []).Where(n => item.Text("receiver_id").Length > 0 ? n.Text("receiver_id") != item.Text("receiver_id") : n.Text("host") != item.Text("host")).Append(item.Clone()).ToArray() }; }
                            // The handshake alone does not prove that the receiver can render
                            // the stream; this line records the codec, transport, timing and
                            // clock role needed to diagnose a silent session.
                            log?.Invoke($"Receiver negotiated: {item.Text("receiver_id", item.Text("host"))}; host {item.Text("host")}; codec {item.Text("codec")}; transport {item.Text("transport")}; timing {item.Text("timing")}; clock_role {item.Text("clock_role")}; {item.Integer("sample_rate")} Hz");
                            if (item.Number("effective_latency_ms") is { } baseline) lock (_sync) _adaptive.Negotiated(baseline);
                        }
                        if (kind is "lead_changed" or "lead_error")
                        {
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                if (kind == "lead_error") _adaptive.Reject(item.Integer("sequence"), item.Integer("session_epoch"), item.Text("message"));
                            }
                            if (kind == "lead_changed") AcceptLatency(item);
                            PublishCurrent(epoch);
                        }
                        if (kind is "clock_status" or "scheduler_status")
                        {
                            lock (_sync) { if (epoch != _generation) continue; _diagnostics = kind == "clock_status" ? _diagnostics with { ClockStatus = item.Clone() } : _diagnostics with { SchedulerStatus = item.Clone() }; }
                        }
                        if (kind is "equalizer_changed" or "equalizer_error")
                        {
                            lock (_sync) { if (epoch != _generation || item.Integer("sequence") != _equalizerSequence) continue; }
                            EqualizerFeedback?.Invoke(kind == "equalizer_error" ? item.Text("message", L.Get("Could not update the equalizer.")) : null);
                        }
                        if (kind == "streaming")
                        {
                            counterHistory.Begin(diagnosticAttempt, item.Integer("session_epoch"));
                            retryFault = null;
                            hasStreamed = true;
                            AcceptLatency(item);
                            startedAt = Stopwatch.GetTimestamp();
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                _transportStreaming = true;
                                _lastArtwork = null;
                                ++_artworkGeneration;
                            }
                            await ApplyLocalMuteAsync().ConfigureAwait(false);
                            log?.Invoke($"Streaming started: {receiver.Id}; target latency {_adaptiveBase} ms; reconnect attempts {attempts}");
                            Publish(epoch, PlaybackState.Streaming);
                            await SendCurrentNowPlayingAsync(connection, session, null, cancellation).ConfigureAwait(false);
                        }
                        else if (kind == "standby")
                        {
                            counterHistory.End();
                            retryFault = null;
                            recoveryHealth.ResetStability();
                            lock (_sync) _adaptive.Suspend();
                            startedAt = Stopwatch.GetTimestamp();
                            await RestoreAudioAsync().ConfigureAwait(false);
                            var message = item.Text("reason") switch
                            {
                                "application_unavailable" => L.Get("Waiting for the selected application to start."),
                                "application_ambiguous" => L.Get("Multiple application instances are running. Select an instance in Settings → Audio capture."),
                                _ => L.Get("AirPlay session released. Waiting for audio.")
                            };
                            Publish(epoch, PlaybackState.Standby, message);
                        }
                        else if (kind == "resuming")
                        {
                            counterHistory.End();
                            recoveryHealth.BeginAttempt(hosts.Values);
                            lock (_sync) _adaptive.Resume(_adaptiveInitial);
                            startedAt = 0; deadline = DateTime.UtcNow + _timing.Connect;
                            // The engine also emits resuming when it first detects audio.
                            var status = retryFault is not null ? Snapshot.Message
                                : hasStreamed ? L.Get("Audio detected; reconnecting…") : L.Get("Connecting…");
                            Publish(epoch, PlaybackState.Connecting, status, failure: retryFault);
                        }
                        else if (kind == "device_volume" && AcceptsVolumeReads() && receiver.IsSoftwareGroup)
                        {
                            var scope = item.Text("volume_scope");
                            if (string.IsNullOrEmpty(scope)) scope = item.Text("host");
                            lock (_sync) { if (epoch != _generation) continue; var id = _memberHosts.FirstOrDefault(p => p.Value == scope).Key; if (id is not null) _memberVolumes[id] = (_memberVolumes.GetValueOrDefault(id) ?? new()).Receive(item); }
                            PublishCurrent(epoch);
                        }
                        else if (kind == "device_volume" && AcceptsVolumeReads() && item.Text("host") == volumeHost)
                        {
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                var wasPending = _deviceVolume.Target is not null;
                                _deviceVolume = _deviceVolume.Receive(item);
                                if (wasPending && _deviceVolume.Target is null) _volumeEdit?.Cancel();
                            }
                            PublishCurrent(epoch);
                        }
                        else if (kind == "remote_command" && startedAt != 0)
                        {
                            lock (_sync) { if (epoch != _generation) continue; }
                            foreach (var command in RemoteCommand.Parse(item))
                            {
                                log?.Invoke($"Remote command from {command.Host ?? "receiver"}: {command.Name}");
                                try { RemoteCommandReceived?.Invoke(command); }
                                catch (Exception error) { log?.Invoke($"Remote command {command.Name} failed: {error.Message}"); }
                            }
                        }
                        else if (kind == "warning" && item.Text("code") == "automatic_start_probe")
                        {
                            // Extend the initial connect deadline once, only if the engine
                            // actually waits. Never reset the timeout on each probe.
                            if (waitForRelease && item.Boolean("waiting_for_release") == true)
                            {
                                deadline += TimeSpan.FromSeconds(45);
                                waitForRelease = false;
                            }
                            log?.Invoke($"Engine warning: {item}");
                        }
                        else if (kind == "warning" && item.Text("code") == "member_setup_retry" && item.Text("phase") == "info")
                        {
                            // A successful retry has no matching recovery event. Keep the
                            // attempt details in the log without latching a Monitor warning.
                            log?.Invoke($"Engine warning: {item}");
                        }
                        else if (kind == "warning" && (startedAt != 0 || item.Text("code") == "forced_latency_below_minimum"))
                        {
                            var notice = EngineNotice.Parse(item);
                            if (notice.Channel is "feedback" or "clock" or "preemption" && item.Boolean("recovered") != true)
                                recoveryHealth.ResetStability();
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                var key = notice.Host + ":" + notice.Channel;
                                if (item.Boolean("recovered") == true) _warnings.Remove(key); else _warnings[key] = notice;
                                _diagnostics = _diagnostics with { Warnings = _warnings.Values.ToArray() };
                            }
                            log?.Invoke($"Engine warning: {item}");
                            if (AdaptivePlan() is not null) lock (_sync) _adaptive.Recovery(item.Text("code"));
                            var current = Snapshot;
                            var takeover = notice.Code == "preempted" && notice.Reason == "takeover";
                            Publish(epoch, current.State, takeover ? L.Get("Another device took over this AirPlay session. AirFlash reclaimed it.") : current.Message);
                        }
                        else if (kind == "transport_metrics" && startedAt != 0)
                        {
                            var metrics = TransportMetrics.Parse(item);
                            if (recoveryHealth.Observe(metrics))
                            {
                                attempts = 0;
                                log?.Invoke("Session retry budget reset reason=receiver_healthy_60s");
                            }
                            AcceptLatency(item);
                            var history = counterHistory.ObserveTransport(_clock.GetUtcNow(), metrics);
                            lock (_sync)
                            {
                                if (epoch != _generation) continue;
                                _diagnostics = _diagnostics with { Transport = counterHistory.LatestTransport ?? metrics, CounterDeltaHistory = history ?? _diagnostics.CounterDeltaHistory };
                            }
                            // One health line per minute in every latency mode; the
                            // adaptive ladder keeps its own line below.
                            if (metrics.SessionUptimeMs is { } reportedUptimeMs && reportedUptimeMs >= 0)
                            {
                                var uptimeMs = (long)reportedUptimeMs;
                                // A reconnect restarts the engine's uptime; start over.
                                if (uptimeMs < _healthUptimeMs) { _healthUptimeMs = 0; _advisoryUptimeMs = 0; _previousHealth = null; }
                                else if (SessionHealth.Due(uptimeMs, _healthUptimeMs))
                                {
                                    _healthUptimeMs = uptimeMs;
                                    var sample = HealthSample.From(metrics, Snapshot.Metrics, Snapshot.TargetLatency);
                                    log?.Invoke($"Session health: {sample.Describe()}");
                                    foreach (var member in metrics.Members)
                                        if (member.RequestedPackets is > 0 || member.RetransmitRequests is > 0)
                                            log?.Invoke($"RTP repairs: host={member.Host}; {SessionHealth.RepairSummary(member)}");
                                    var tight = SessionHealth.LooksTight(sample, _previousHealth);
                                    _previousHealth = sample;
                                    // Fixed targets cannot raise their own headroom, so the
                                    // log states the case instead of changing playback.
                                    if (tight && AdaptivePlan() is null && SessionHealth.AdvisoryDue(uptimeMs, _advisoryUptimeMs))
                                    {
                                        _advisoryUptimeMs = uptimeMs;
                                        log?.Invoke($"Fixed latency looks tight: {sample.Describe()}");
                                    }
                                }
                            }
                            if (AdaptivePlan() is not null)
                            {
                                bool fresh; lock (_sync) fresh = _adaptive.Observe(metrics);
                                if (fresh && metrics.SessionUptimeMs is { } uptime && (int)(uptime / 1000) % 10 == 0)
                                    log?.Invoke($"Adaptive latency health: stream_epoch={metrics.SessionEpoch}; effective_ms={_adaptive.Current}; p99_ms={metrics.IntervalLatenessP99Ms}; active_underruns={metrics.UnderrunsActive}; idle_underruns={metrics.UnderrunsIdle}; rebuilds={_adaptive.Rebuilds}");
                            }
                            var current = Snapshot; Publish(epoch, current.State, current.Message);
                        }
                        else if (kind == "capture_metrics" && item.TryGetProperty("metrics", out var metrics))
                        {
                            var parsed = new StreamMetrics(metrics.Number("capture_to_send_p95_ms"), metrics.Number("max_queue_age_ms"), metrics.Integer("underrun_packets"), metrics.Integer("dropped_frames"), metrics.Integer("input_rate") is { } rate ? (int)rate : null,
                                metrics.Integer("rebinds"), metrics.Integer("silent_probes"), metrics.Integer("rebind_storms"),
                                metrics.Text("input_format") is { Length: > 0 } format ? format : null, metrics.Boolean("bit_exact"), metrics.Integer("slips"), metrics.Number("slip_interval_s"))
                            {
                                PaddedFrames = metrics.Unsigned("padded_frames"),
                                FullyPaddedPackets = metrics.Unsigned("fully_padded_packets")
                            };
                            if (counterHistory.ObserveCapture(_clock.GetUtcNow(), parsed) is { } history)
                            {
                                lock (_sync)
                                {
                                    if (epoch != _generation) continue;
                                    _diagnostics = _diagnostics with { CounterDeltaHistory = history };
                                }
                            }
                            var current = Snapshot;
                            // Once per capture format: say out loud what the audio actually
                            // goes through, so a quality report needs no engine log.
                            if (parsed.InputFormat is { } chainInput && chainInput != current.Metrics?.InputFormat)
                                log?.Invoke(ChainLine(parsed, sampleRate));
                            Publish(epoch, current.State, current.Message, metrics: parsed);
                        }
                        await CheckAdaptiveAsync(connection, session, epoch, cancellation).ConfigureAwait(false);
                    }
                }
                finally
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(connection, _connection))
                        {
                            _diagnosticStreaming = false;
                            EndDiagnosticRequestLocked();
                        }
                    }
                    ClearConnection(connection);
                    await RequestStopAsync(connection, session).ConfigureAwait(false);
                    // One desktop row per IPC session, written before the catch
                    // decides whether to reconnect: the engine's row for this
                    // session already exists or is being written now. The join key
                    // is this id; the engine appends "-<session_epoch>".
                    _sessionRecords(DesktopSessionLog.FromFaults(session, reconnects, transportFaults));
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (EngineShutdownException) { throw; }
            catch (Exception error)
            {
                await RestoreAudioAsync().ConfigureAwait(false);
                if (cancellation.IsCancellationRequested) return;
                if (error is AdaptiveRebuild rebuild)
                {
                    if (!_adaptive.ConsumeRebuild(_settings.MaxReconnectAttempts))
                    {
                        var exhausted = new EngineFailure(new("adaptive_recovery_exhausted", "", "scheduler", L.Get("Adaptive recovery could not stabilize playback. Reconnect to try again."), false));
                        if (RecordFailure(epoch, exhausted) is { } failure) Publish(epoch, PlaybackState.Error, failure.Detail, failure: failure);
                        return;
                    }
                    log?.Invoke($"Adaptive latency rebuilding: target_ms={rebuild.Target}; reason={rebuild.Message}; rebuild={_adaptive.Rebuilds}/{_settings.MaxReconnectAttempts}");
                }
                ++attempts;
                if (RecordFailure(epoch, error) is not { } notice) return;
                Publish(epoch, FailureState(notice), FailureMessage(receiver, notice), failure: notice);
                // A preempted receiver belongs to another controller now; retrying
                // would fight it. The user gets an explicit reconnect action instead.
                if (notice.Code is "preempted" or "ownership_unconfirmed")
                {
                    log?.Invoke($"Session automatic recovery blocked; code={notice.Code}; manual_reconnect_required=true");
                    return;
                }
                var recoveryAllowed = _settings.ForceReconnect || receiver.IsSoftwareGroup || notice.Code is "timeline_expired" or "clock_lost" or "adaptive_rebuild" || (retryFault is not null && (notice.Code is "host_error" or "network_error" || notice.Retryable == true));
                if (!recoveryAllowed || attempts > _settings.MaxReconnectAttempts || notice.Retryable == false || notice.Retryable is null && IsAuthenticationFailure(error.Message)) return;
                retryFault = notice;
                // This is the one reconnect notion the desktop already has; the
                // companion record only reports it, it does not add a second one.
                ++reconnects;
                transportFaults.Add(notice.Code);
            }
            var delay = TimeSpan.FromMilliseconds(Math.Min(_timing.Retry.TotalMilliseconds * Math.Pow(2, attempts - 1), 8000));
            log?.Invoke($"Session reconnect reason=transport_fault; code={_diagnostics.LastFault?.Code}; attempt={attempts}; delay_ms={delay.TotalMilliseconds}");
            Publish(epoch, PlaybackState.Connecting, L.Format("Disconnected; reconnecting ({0}/{1})", attempts, _settings.MaxReconnectAttempts), failure: retryFault);
            await Task.Delay(delay, cancellation).ConfigureAwait(false);
            lock (_sync) { if (epoch == _generation) _diagnostics = _diagnostics with { ReconnectCount = _diagnostics.ReconnectCount + 1 }; }
        }
    }
    private async Task PairMembersAsync(Receiver receiver, Func<Receiver, CancellationToken, Task<string?>> requestPin, long epoch, CancellationToken cancellation)
    {
        foreach (var member in receiver.Peers.OrderByDescending(p => p.IsLeader))
        {
            if (EndIfShuttingDown(epoch)) throw new PairCancelledException();
            await using var connection = factory.Open();
            var session = Guid.NewGuid().ToString("N");
            SetConnection(connection, session);
            try
            {
                Publish(epoch, PlaybackState.Pairing, L.Format("Pairing {0} ({1})", member.Name, member.Address));
                await connection.SendAsync(session, "hello", null, cancellation).ConfigureAwait(false);
                EngineHandshake.RequireCapabilities(await ReadEventAsync(connection, session, _timing.Connect, cancellation).ConfigureAwait(false), member.RequiresPassword ? ["receiver_password"] : []);
                await connection.SendAsync(session, "pair", new { password_required = member.RequiresPassword, peer = new { host = await ResolveAsync(member.Address, cancellation).ConfigureAwait(false), port = member.Port } }, cancellation).ConfigureAwait(false);
                await using var events = new PairingEvents(this, connection, session, cancellation);
                while (true)
                {
                    var item = await events.ReadAsync(_timing.Connect, cancellation).ConfigureAwait(false);
                    switch (item.Text("event"))
                    {
                        case "pin_required":
                        case "password_required":
                            {
                                var passwordPrompt = item.Text("event") == "password_required";
                                var input = await RequestPairingInputAsync(events, member with { RequiresPassword = passwordPrompt }, requestPin, cancellation).ConfigureAwait(false);
                                if (input.Paired) goto Paired;
                                var pin = input.Pin;
                                if (passwordPrompt ? !ReceiverPassword.IsValid(pin) : string.IsNullOrWhiteSpace(pin))
                                {
                                    Publish(epoch, PlaybackState.Idle, L.Get("Pairing cancelled."));
                                    throw new PairCancelledException();
                                }
                                cancellation.ThrowIfCancellationRequested();
                                await connection.SendAsync(session, "pair_pin", new { pin }, cancellation).ConfigureAwait(false);
                            }
                            break;
                        case "paired": goto Paired;
                        case "error": throw new EngineFailure(EngineNotice.Parse(item));
                        case "stopped": throw new IOException(L.Get("The audio session ended unexpectedly."));
                    }
                }
            Paired:;
            }
            finally { ClearConnection(connection); await RequestStopAsync(connection, session).ConfigureAwait(false); }
        }
    }
    private async Task<(string? Pin, bool Paired)> RequestPairingInputAsync(PairingEvents events, Receiver member,
        Func<Receiver, CancellationToken, Task<string?>> requestPin, CancellationToken cancellation)
    {
        using var promptDeadline = new CancellationTokenSource(_timing.Pin, _clock);
        using var promptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, promptDeadline.Token);
        Task<string?>? prompt = null;
        try
        {
            // The same single read survives input submission. Canceling a pending
            // StreamReader read here could consume a reply without delivering it.
            var pending = events.Pending;
            prompt = requestPin(member, promptCancellation.Token);
            while (true)
            {
                promptCancellation.Token.ThrowIfCancellationRequested();
                await Task.WhenAny(prompt, pending).WaitAsync(promptCancellation.Token).ConfigureAwait(false);
                // A terminal event already observed by the reader wins over a
                // concurrently completed prompt, before any pair_pin is sent.
                if (pending.IsCompleted)
                {
                    var item = await events.ReadAsync(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false);
                    switch (item.Text("event"))
                    {
                        case "error": throw new EngineFailure(EngineNotice.Parse(item));
                        case "stopped": throw new IOException(L.Get("The audio session ended unexpectedly."));
                        case "paired": return (null, true);
                    }
                    pending = events.Pending;
                    continue;
                }
                promptCancellation.Token.ThrowIfCancellationRequested();
                return (await prompt.ConfigureAwait(false), false);
            }
        }
        finally
        {
            // Close and join a cancellation-aware dialog before publishing a
            // fault or opening the next member. Its cleanup cannot replace the
            // original engine error, EOF, timeout or caller cancellation.
            try { await promptCancellation.CancelAsync().ConfigureAwait(false); } catch { }
            if (prompt is not null) try { await prompt.ConfigureAwait(false); } catch { }
        }
    }
    private sealed class PairingEvents(SessionController controller, IEngineConnection connection, string session, CancellationToken cancellation) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        private Task<JsonElement>? _pending;
        public Task<JsonElement> Pending => _pending ??= controller.ReadEventAsync(connection, session, Timeout.InfiniteTimeSpan, _lifetime.Token);
        public async Task<JsonElement> ReadAsync(TimeSpan wait, CancellationToken token)
        {
            JsonElement item;
            try { item = await Pending.WaitAsync(wait, controller._clock, token).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TimeoutException(L.Get("The audio engine response timed out.")); }
            _pending = null;
            return item;
        }
        public async ValueTask DisposeAsync()
        {
            try { await _lifetime.CancelAsync().ConfigureAwait(false); } catch { }
            if (_pending is not null) try { await _pending.ConfigureAwait(false); } catch { }
            _lifetime.Dispose();
        }
    }
    private static PlaybackState FailureState(EngineNotice notice) => notice.Code == "preempted" ? PlaybackState.Preempted : PlaybackState.Error;
    private static string FailureMessage(Receiver? receiver, EngineNotice notice) => notice.Code switch
    {
        // The engine separates a single takeover from hitting the consecutive
        // limit so the user knows whether reconnecting can help.
        "preempted" when notice.Reason == "limit" => L.Get("Another device keeps taking over this AirPlay session. AirFlash yielded and will not reconnect automatically."),
        "preempted" => L.Get("Another device took over this AirPlay session. Reconnect to claim it back."),
        "ownership_unconfirmed" => L.Get("Receiver session ownership could not be confirmed. Automatic recovery is paused. Reconnect manually to continue."),
        _ => GateFailure.Message(receiver, notice) ?? notice.Detail
    };
    private EngineNotice? RecordFailure(long epoch, Exception error)
    {
        // A failure to reach the receiver is desktop evidence, not an engine
        // verdict: keep it distinct from engine protocol errors so the gate
        // classifier does not blame the network for an IPC problem.
        var notice = error switch
        {
            EngineFailure engineFailure => engineFailure.Notice,
            AdaptiveRebuild adaptive => new EngineNotice("adaptive_rebuild", "", "scheduler", adaptive.Message, true),
            EngineShutdownException shutdown => new EngineNotice("engine_cleanup_failed", "", "desktop", shutdown.Message, false),
            SocketException socket => new EngineNotice("network_error", "", "desktop", socket.Message, true),
            NetworkFailure network => new EngineNotice("network_error", "", "desktop", network.Message, true),
            _ => new EngineNotice("host_error", "", "desktop", error.Message)
        };
        PlaybackDiagnostics diagnostics;
        lock (_sync)
        {
            if (epoch != _generation) return null;
            if (notice.Code is "preempted" or "ownership_unconfirmed") _manualRecoveryRequired = true;
            // A failed reconnect must not erase the last streaming failure snapshot.
            diagnostics = _diagnostics = _diagnostics with { LastFault = notice, CaptureBeforeFault = _snapshot.Metrics ?? _diagnostics.CaptureBeforeFault, TransportBeforeFault = _diagnostics.Transport ?? _diagnostics.TransportBeforeFault };
        }
        log?.Invoke($"Session failure: {JsonSerializer.Serialize(diagnostics)}\n{error}");
        return notice;
    }
    private sealed class PairCancelledException : OperationCanceledException;
    private sealed class AdaptiveRebuild(int target, string reason) : IOException(reason)
    {
        public int Target { get; } = target;
    }
    private sealed class NetworkFailure : IOException
    {
        public NetworkFailure(string message) : base(message) { }
    }
    private static bool IsAuthenticationFailure(string message) => new[] { "pairing", "srp", "verification", "credentials", "signature", "identity", "authentication" }.Any(word => message.Contains(word, StringComparison.OrdinalIgnoreCase));
    private void SetConnection(IEngineConnection connection, string session) { lock (_sync) { _connection = connection; _sessionId = session; _equalizerReady = false; _sentStandby = null; ResetSoundGlowConnection(); } }
    private void ClearConnection(IEngineConnection connection) { lock (_sync) if (ReferenceEquals(_connection, connection)) { _connection = null; _sessionId = null; _equalizerReady = false; _sentStandby = null; ResetSoundGlowConnection(); } }
    private void ResetSoundGlowConnection()
    {
        _soundGlowSupported = _playerArtworkSupported = false;
        _lastArtwork = null;
        ++_artworkGeneration;
    }
    private static async Task RequestStopAsync(IEngineConnection connection, string session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await connection.SendAsync(session, "stop", null, timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
    }
    private async Task<JsonElement> ReadEventAsync(IEngineConnection connection, string session, TimeSpan wait, CancellationToken cancellation)
    {
        using var deadline = new CancellationTokenSource(wait, _clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        try
        {
            while (true)
            {
                var item = await EngineEvents.ReadAsync(connection, timeout.Token).ConfigureAwait(false) ?? throw new IOException(L.Get("The audio engine exited."));
                if (item.Number("version") == 1 && item.Text("session_id") == session) return item;
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new TimeoutException(L.Get("The audio engine response timed out.")); }
    }
    private static async Task<string> ResolveAsync(string host, CancellationToken cancellation)
    {
        try
        {
            return await ReceiverCapabilityCatalog.ResolveIPv4Async(host, cancellation).ConfigureAwait(false)
                ?? throw new NetworkFailure(L.Format("Cannot resolve IPv4 address: {0}", host));
        }
        catch (SocketException error) { throw new NetworkFailure(L.Format("Cannot resolve IPv4 address: {0} ({1})", host, error.Message)); }
    }
    private bool MuteRecoveryAvailable(AppSettings settings) => !settings.ShouldMuteEndpoint
        || audio is not IMuteRecoveryService recovery || recovery.Recovery.CanMute;
    private void EnsureMuteReady(AppSettings settings)
    {
        if (!MuteRecoveryAvailable(settings))
            throw new InvalidOperationException(L.Get("Review local audio recovery before starting playback that mutes this PC."));
    }
    private async Task RestoreAudioAsync()
    {
        lock (_sync) _transportStreaming = false;
        await ApplyLocalMuteAsync().ConfigureAwait(false);
    }
    private async Task ApplyLocalMuteAsync()
    {
        await _audioWriter.WaitAsync().ConfigureAwait(false);
        try
        {
            bool mute; string? endpoint;
            lock (_sync) { mute = _transportStreaming && _settings.ShouldMuteEndpoint; endpoint = _settings.EffectiveEndpoint; }
            if (mute) await audio.MuteAsync(endpoint).ConfigureAwait(false);
            else await RestoreAudioCoreAsync().ConfigureAwait(false);
        }
        finally { _audioWriter.Release(); }
    }
    private async Task RestoreAudioCoreAsync()
    {
        try { await audio.RestoreAsync().ConfigureAwait(false); } catch (Exception error) { log?.Invoke(L.Format("Failed to restore local mute state: {0}", error.Message)); }
    }
    private void Publish(long epoch, PlaybackState state, string message = "", StreamMetrics? metrics = null, EngineNotice? failure = null)
    {
        SessionSnapshot snapshot;
        lock (_sync)
        {
            if (epoch != _generation) return;
            // Refreshing metrics must preserve the current error. Diagnostics.LastFault
            // also survives recovery and therefore cannot identify that error.
            if (_snapshot.Generation == epoch && _snapshot.State == state && _snapshot.Message == message)
                failure ??= _snapshot.CurrentFault;
            var hint = state == PlaybackState.Error && failure is not null ? GateFailure.ActionHint(failure) ?? "" : "";
            snapshot = new(state, _receiver, message, metrics ?? _snapshot.Metrics, _receiver is null ? 0 : _adaptive.Current > 0 ? _adaptive.Current : _settings.Latency(_receiver), _diagnostics, _receiver is null ? 0 : _snapshot.StreamRate, _deviceVolume, new Dictionary<string, DeviceVolumeState>(_memberVolumes)) { Generation = epoch, Latency = _adaptive.Runtime, PendingLatency = _adaptive.Pending?.Action.Target, ActionHint = hint, CurrentFault = failure };
            _snapshot = snapshot;
        }
        Changed?.Invoke(snapshot);
    }
    public async ValueTask DisposeAsync()
    {
        BeginShutdown();
        lock (_sync) { _equalizerDisposed = true; _equalizerEdit?.Cancel(); _equalizerEdit = null; _equalizerEditTask = null; }
        await StopAsync().ConfigureAwait(false);
        _serial.Dispose();
        _audioWriter.Dispose();
    }
}
