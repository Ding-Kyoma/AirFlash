using System.Collections.ObjectModel;
using System.Windows.Threading;
using AirFlash.App.Services;
using AirFlash.Core;
namespace AirFlash.App.ViewModels;

public sealed class AppViewModel : ObservableObject, IAsyncDisposable
{
    private readonly ISettingsStore _store;
    private readonly IDiscoveryService _discovery;
    private readonly IAutostart _autostart;
    private readonly IAudioService _audio;
    private readonly IMuteRecoveryService? _recovery;
    private int _propertyPending;
    private Task _propertyRetry = Task.CompletedTask;
    private string? _recoveryError;
    private readonly Dispatcher _dispatcher;
    private readonly EngineInitialization? _engine;
    private readonly IRestartService _restart;
    private static readonly System.Net.Http.HttpClient UpdateClient = new() { MaxResponseContentBufferSize = 1024 * 1024 };
    private bool _resetting, _resetCompleted;
    public IReceiverCapabilityCatalog ReceiverCapabilities { get; }
    public event Action? ResetCompleted;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly Dictionary<string, Receiver> _known = [];
    public IReadOnlyDictionary<string, string> ReceiverMigrations { get; private set; } = new Dictionary<string, string>();
    private readonly HashSet<string> _autoAttempted = [];
    private long _eligibilityRevision;
    private int _pendingEligibility;
    private TaskCompletionSource? _eligibilitySettled;
    private readonly DispatcherTimer _volumeTimer;
    // Coalesces the bursts of Windows volume events that one turn of a knob produces.
    private readonly DispatcherTimer _systemVolumeTimer;
    private readonly ISystemVolumeSource? _systemVolume;
    private int? _systemVolumeLevel;
    private bool _systemVolumeSynced;
    private readonly DispatcherTimer _autoTimer;
    private readonly DispatcherTimer _startupDiscoveryTimer;
    private readonly DispatcherTimer _discoverySearchTimer;
    private bool _started, _panelVisible, _receiversPageVisible, _startupDiscovery, _discoveryRequested, _isDiscovering, _searchSettled;
    public bool IsDiscovering => _isDiscovering;
    public string DiscoveryEmptyTitle => IsDiscovering && !_searchSettled ? L.Get("Searching for receivers") : L.Get("No receivers found");
    public string DiscoveryStatus => IsDiscovering ? L.Get("Searching for receivers") : L.Get("Discovery paused. Showing previous results.");
    private AppSettings _settings;
    private SessionSnapshot _snapshot = new(PlaybackState.Idle);
    private string _notice = "";
    private bool _noticeDismissed;
    private bool _volumeDirty, _autoSuppressed, _closing;
    private string? _defaultEndpoint;
    private long _editRevision;
    private Task _startup = Task.CompletedTask;
    private Task? _disposeTask;
    private bool _disposing;
    private bool _monitorVisible;
    private readonly Dictionary<string, string> _monitorValues = [];
    public EndpointCatalog Endpoints { get; }
    public IApplicationCatalog Applications { get; }
    public UpdateCheckState Updates { get; }
    public bool IsClosing => _closing;
    public SessionController Session { get; }
    public NowPlayingPump NowPlaying { get; }
    private readonly CancellationTokenSource _nowPlayingStop;
    private readonly Task _nowPlayingWork;
    public ObservableCollection<ReceiverViewModel> Receivers { get; } = [];
    public IReadOnlyList<Receiver> AllReceivers => _known.Values.Concat(SoftwareStereo.Resolve(_known.Values, _settings)).Select(_settings.WithDisplayName).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    public AppSettings Settings => _settings;
    public SessionSnapshot Snapshot => _snapshot;
    private Task? _stopTask;
    private long _playIntent;
    public bool IsStopping { get; private set; }
    public string Notice
    {
        get => _notice;
        private set
        {
            if (_notice == value) return;
            _notice = value;
            _noticeDismissed = false;
            Notify();
            Notify(nameof(ErrorDetails));
            RefreshNoticeBanner();
        }
    }
    public bool HasNotice => !_noticeDismissed && !string.IsNullOrWhiteSpace(Notice);
    public RelayCommand DismissNoticeCommand { get; }
    private void DismissNotice()
    {
        _noticeDismissed = true;
        RefreshNoticeBanner();
    }
    private void RefreshNoticeBanner()
    {
        Notify(nameof(HasNotice));
        DismissNoticeCommand.Refresh();
    }
    public int MasterVolume { get => _settings.MasterVolume; set { if (_closing || _resetting) return; value = Math.Clamp(value, 0, 100); if (value == _settings.MasterVolume) return; _settings.MasterVolume = value; VolumeChanged(); Notify(); } }
    public bool Muted => Session.Muted;
    public string MuteLabel => Muted ? L.Get("Unmute") : L.Get("Mute");
    public string StatusTitle => IsStopping ? L.Get("Disconnecting…") : Session.NeedsCleanup ? L.Get("Connection error") : _snapshot.State switch { PlaybackState.Connecting => L.Get("Connecting"), PlaybackState.Streaming => L.Get("Playing"), PlaybackState.Standby => L.Get("Standby"), PlaybackState.Pairing => L.Get("Pairing"), PlaybackState.Error => L.Get("Connection error"), PlaybackState.Preempted => L.Get("Taken over by another device"), _ => L.Get("Ready") };
    public string StatusDetail => IsStopping ? L.Get("Stopping playback and disconnecting…") : Session.NeedsCleanup ? L.Get("The audio engine could not stop. Try disconnecting again.") : _snapshot.Message.Length > 0 ? _snapshot.Message : _snapshot.IsActive
        ? L.Format("{0} · target {1} ms", _snapshot.Receiver?.Name, _snapshot.TargetLatency)
            + (_snapshot.PendingLatency is { } target ? " · " + L.Format("Adjusting to {0} ms…", target) : "")
        : L.Get("Select a receiver to play system audio");
    public string PanelStatusDetail => !IsStopping && !Session.NeedsCleanup && _snapshot.State == PlaybackState.Streaming
        && _snapshot.Message.Length == 0 && _snapshot.PendingLatency is null ? "" : StatusDetail;
    public string LatencyDetail
    {
        get
        {
            if (!_snapshot.IsActive || _snapshot.Receiver is not { } receiver) return "";
            var details = new List<string>();
            foreach (var item in _snapshot.Diagnostics?.Negotiated ?? [])
            {
                if (item.Number("effective_latency_ms") is not { } effective || item.Number("requested_latency_ms") is not { } requested) continue;
                var text = L.Format("Requested {0} ms · engine plan {1} ms", requested.ToString("0.#"), effective.ToString("0.#"));
                if (item.Number("receiver_latency_min_ms") is { } minimum)
                {
                    text += " · " + L.Format("Receiver reports a minimum of {0} ms.", minimum.ToString("0.#"));
                    if (item.Boolean("force_latency") == true && requested < minimum)
                        text += "\n" + L.Format("Below the receiver's reported minimum: continuing at {0} ms. Playback may be rejected or silent.", requested.ToString("0.#"));
                }
                if (receiver.IsGroup) text = (receiver.Peers.FirstOrDefault(p => p.Id == item.Text("receiver_id"))?.Name ?? receiver.Name) + ": " + text;
                details.Add(text);
            }
            return string.Join("\n", details);
        }
    }
    public string MonitorLatency => _snapshot.Metrics?.CaptureToSendP95 is { } ms ? $"{ms:F1} ms" : "—";
    public string MonitorQueue => _snapshot.Metrics?.MaxQueueAge is { } ms ? $"{ms:F1} ms" : "—";
    public string MonitorUnderruns => _snapshot.Metrics?.Underruns?.ToString() ?? "—";
    public string MonitorDrops => _snapshot.Metrics?.DroppedFrames?.ToString() ?? "—";
    public string MonitorPaddedFrames => _snapshot.Metrics?.PaddedFrames?.ToString() ?? "—";
    public string MonitorFullyPaddedPackets => _snapshot.Metrics?.FullyPaddedPackets?.ToString() ?? "—";
    public string MonitorRate => _snapshot.Metrics is { InputRate: > 0 } m ? $"{m.InputRate:N0} Hz" : "—";
    public string MonitorStreamRate => _snapshot.StreamRate is { } rate and > 0 ? $"{rate:N0} Hz · 16-bit" : "—";
    /// <summary>Capture format -> whether it was copied or resampled -> stream rate.</summary>
    public string MonitorChain
    {
        get
        {
            if (_snapshot.Metrics is not { InputFormat: { Length: > 0 } input } metrics) return "—";
            var path = metrics.BitExact == true ? L.Get("bit-exact") : L.Get("resampled");
            var rate = _snapshot.StreamRate is { } stream and > 0 ? $" → {stream:N0} Hz · 16-bit" : "";
            var slips = metrics.Slips is { } count and > 0 ? " · " + L.Format("{0} one-frame corrections", count) : "";
            return $"{input} → {path}{rate}{slips}";
        }
    }
    public string MonitorRecoveries => _snapshot.Diagnostics?.Transport?.SenderLateRecoveries?.ToString() ?? "—";
    public string MonitorSkipped => _snapshot.Diagnostics?.Transport?.SkippedPackets?.ToString() ?? "—";
    public string MonitorReconnects => _snapshot.Diagnostics?.ReconnectCount.ToString() ?? "—";
    public string MonitorSessionUptime => _snapshot.Diagnostics?.Transport?.SessionUptimeMs is { } ms ? TimeSpan.FromMilliseconds(ms).ToString(@"d\.hh\:mm\:ss") : "—";
    public string MonitorWarnings => _snapshot.Diagnostics?.Warnings is { Count: > 0 } warnings ? string.Join("\n", warnings.Select(w => w.Detail)) : "—";
    public string MonitorLastFault => _snapshot.Diagnostics?.LastFault?.Detail ?? "—";
    public string MonitorNegotiated => string.Join("\n", (_snapshot.Diagnostics?.Negotiated ?? []).Select(n => $"{n.Text("host")} · {n.Text("codec")} · {n.Integer("sample_rate")} Hz · {n.Text("transport")} · {n.Text("timing")} · {n.Text("channel")} · {n.Integer("sync_offset_ms")} ms"))
        + "\n" + (_snapshot.Diagnostics?.ClockStatus?.ToString() ?? "—") + "\n" + (_snapshot.Diagnostics?.SchedulerStatus?.ToString() ?? "—");
    public ObservableCollection<TransportMemberViewModel> MonitorMembers { get; } = [];
    public string MonitorBeforeFault
    {
        get
        {
            if (_snapshot.Diagnostics is not { LastFault: not null } diagnostics) return "—";
            var capture = diagnostics.CaptureBeforeFault;
            var summary = L.Format("Local underruns: {0}; local drops: {1}; local p95: {2}", capture?.Underruns?.ToString() ?? "—", capture?.DroppedFrames?.ToString() ?? "—", capture?.CaptureToSendP95 is { } ms ? $"{ms:F1} ms" : "—");
            summary += "\n" + L.Format("Local padded output frames: {0}; wholly padded capture pulls: {1}",
                capture?.PaddedFrames?.ToString() ?? "—", capture?.FullyPaddedPackets?.ToString() ?? "—");
            if (diagnostics.TransportBeforeFault is { } transport)
            {
                summary += "\n" + L.Format("Sender recoveries: {0}; skipped packets: {1}", transport.SenderLateRecoveries?.ToString() ?? "—", transport.SkippedPackets?.ToString() ?? "—");
                summary += "\n" + string.Join("\n", transport.Members.Select(m => m.Host + "\n" + new TransportMemberViewModel(m).Summary));
            }
            return summary;
        }
    }
    public string ActionHint => _snapshot.State == PlaybackState.Error ? _snapshot.ActionHint : "";
    public string ErrorDetails => ErrorDetailsText.For(_snapshot, Notice);
    /// <summary>The receiver now belongs to another controller. Reconnecting is a
    /// deliberate user action, never the automatic transport retry.</summary>
    public bool CanReconnect => _snapshot.Receiver is { } receiver && ReconnectTarget(receiver) is not null;
    public string EngineVersion { get; set; } = L.Get("Unknown");
    public bool EngineReady => _engine is null || _engine.State == EngineAvailability.Ready;
    public bool EngineFailed => _engine?.State == EngineAvailability.Failed;
    public bool MuteReady => !_settings.ShouldMuteEndpoint || _recovery is null || _recovery.Recovery.CanMute;
    public bool HasMuteRecovery => _recovery is not null && !_recovery.Recovery.CanMute;
    public MuteRecoverySnapshot MuteRecovery => _recovery?.Recovery ?? new(0, MuteRecoveryStatus.Ready, []);
    public string MuteRecoveryMessage => !HasMuteRecovery ? "" : _recoveryError ?? (_recovery!.Recovery.Status switch
    {
        MuteRecoveryStatus.NotInitialized => L.Get("Checking local audio recovery…"),
        MuteRecoveryStatus.Busy => L.Get("Another AirFlash instance owns local audio recovery. Muting playback is paused."),
        MuteRecoveryStatus.Unreadable => L.Get("Local audio recovery could not be read. Muting playback is paused."),
        MuteRecoveryStatus.Unrecognized => L.Get("The saved local audio recovery record is not supported. Review it before muting playback."),
        _ => L.Get("Review the previous local audio mute state before starting playback that mutes this PC.")
    });
    public AsyncCommand ReviewMuteRecoveryCommand { get; }
    public event Action? MuteRecoveryRequested;
    public string EngineMessage => EngineReady ? "" : EngineFailed
        ? L.Format("The audio engine could not start: {0}", _engine!.Error)
        : L.Get("Initializing audio engine…");
    public AsyncCommand RetryEngineCommand { get; }
    public bool CanEditGlobalLatency => !_closing && !_resetting && !IsStopping && !(_snapshot.State is PlaybackState.Connecting or PlaybackState.Streaming or PlaybackState.Standby && _snapshot.Receiver is { } receiver && _settings.UsesDeviceLatency(receiver));
    public string GlobalLatencyHint => IsStopping ? L.Get("Disconnecting…") : CanEditGlobalLatency ? "" : L.Get("This device uses its receiver latency mode. Adjust it in Settings → Receivers.");
    public ObservableCollection<StreamChoice> LatencyChoices { get; } = [];
    public string LatencyMode { get => _settings.LatencyMode; set { if (!CanEditGlobalLatency || value == _settings.LatencyMode || value is null) return; _settings.LatencyMode = value; VolumeChanged(); Notify(); RefreshGlobalLatency(); } }
    private void RefreshGlobalLatency() { Notify(nameof(CanEditGlobalLatency)); Notify(nameof(GlobalLatencyHint)); }
    internal void RefreshLatencyChoices() => StreamChoice.Update(LatencyChoices, Choices.LatenciesFor(_settings.CustomBufferMs));
    public AsyncCommand StopCommand { get; }
    public AsyncCommand ReconnectCommand { get; }
    public AsyncCommand MuteCommand { get; }
    public event Action? SettingsChanged;
    public event Action? CatalogChanged;
    public AppViewModel(ISettingsStore store, IDiscoveryService discovery, IAutostart autostart, IAudioService audio, IEngineFactory factory, Dispatcher dispatcher, EngineInitialization? engine = null, IApplicationCatalog? applications = null, IReceiverCapabilityCatalog? receiverCapabilities = null, IRestartService? restart = null, UpdateCheckState? updates = null)
    {
        DismissNoticeCommand = new(DismissNotice, () => HasNotice);
        _engine = engine;
        _restart = restart ?? new RestartService();
        Updates = updates ?? new UpdateCheckState(new UpdateService(UpdateClient), Version.TryParse(AppPaths.Version, out var version) ? version : new Version(0, 0, 0));
        ReceiverCapabilities = receiverCapabilities ?? new ReceiverCapabilityCatalog(factory);
        RetryEngineCommand = new(() => _engine?.InitializeAsync() ?? Task.CompletedTask, ShowError, () => EngineFailed && !_closing);
        if (_engine is not null) _engine.Changed += EngineChanged;
        _store = store; _discovery = discovery; _autostart = autostart; _audio = audio; _dispatcher = dispatcher;
        Applications = applications ?? new ApplicationCatalog(factory);
        _recovery = audio as IMuteRecoveryService;
        if (_recovery is not null) _recovery.RecoveryChanged += RecoveryChanged;
        if (audio is AudioService windowsAudio) windowsAudio.NonNamePropertyChanged += OnNonNamePropertyChanged;
        ReviewMuteRecoveryCommand = new(async () =>
        {
            await RefreshMuteRecoveryAsync();
            if (!_closing && HasMuteRecovery) MuteRecoveryRequested?.Invoke();
        }, RecoveryFailed, () => !_closing && HasMuteRecovery);
        Endpoints = new(audio, dispatcher);
        Endpoints.DevicesChanged += () => OnEndpointsChangedAsync(recoveryOnly: false);
        Endpoints.Failed += ShowError;
        _settings = store.Load();
        _discovery.SetInterface(_settings.DiscoveryInterfaceId);
        Session = new(factory, audio, AppPaths.Log);
        Session.Changed += SessionChanged;
        // A receiver's own buttons arrive as transport commands; forward them to the
        // media keys so the app that is playing reacts, without touching the stream.
        _nowPlayingStop = new();
        var nowPlayingSource = new AirFlash.App.Metadata.SmtcNowPlayingSource(AppPaths.Log, () => Session.PlayerArtworkGeneration);
        Session.RemoteCommandReceived += command =>
        {
            if (command.Name is "play" or "pause")
            {
                _ = nowPlayingSource.ExecuteAsync(command, _nowPlayingStop.Token);
                return;
            }
            if (command.VirtualKey is not { } key) return;
            _dispatcher.BeginInvoke(() => AirFlash.App.Input.MediaKeys.Press(key, AppPaths.Log));
        };
        // Now Playing is polled from SMTC and pushed only when it actually changed;
        // the engine turns it into the receiver's SET_PARAMETER payloads.
        NowPlaying = new NowPlayingPump(nowPlayingSource, log: AppPaths.Log);
        NowPlaying.SourceCleared += Session.ClearNowPlaying;
        _nowPlayingWork = Task.Run(() => NowPlaying.RunAsync(now => _ = Session.PublishNowPlayingAsync(now, _nowPlayingStop.Token), _nowPlayingStop.Token));
        _discovery.Changed += list =>
        {
            BeginEligibilityChange();
            _dispatcher.BeginInvoke(() => OnDiscovered(list));
        };
        _discovery.Failed += message => _dispatcher.BeginInvoke(() => ShowError(new IOException(message)));
        _discovery.RunningChanged += running => _dispatcher.BeginInvoke(() =>
        {
            if (_closing) return;
            _isDiscovering = running && _discoveryRequested; Notify(nameof(IsDiscovering)); Notify(nameof(DiscoveryEmptyTitle)); Notify(nameof(DiscoveryStatus));
        });
        _volumeTimer = new(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, async (_, _) => { _volumeTimer!.Stop(); try { await FlushVolumeAsync(); } catch (Exception error) { ShowError(error); } }, dispatcher);
        _volumeTimer.Stop();
        _systemVolumeTimer = new(TimeSpan.FromMilliseconds(80), DispatcherPriority.Background, (_, _) => { _systemVolumeTimer!.Stop(); ApplySystemVolume(); }, dispatcher);
        _systemVolumeTimer.Stop();
        _systemVolume = audio as ISystemVolumeSource;
        if (_systemVolume is not null) _systemVolume.SystemVolumeChanged += OnSystemVolumeChanged;
        _autoTimer = new(TimeSpan.FromMilliseconds(900), DispatcherPriority.Background, async (_, _) => { _autoTimer!.Stop(); try { await TryAutoConnectAsync(); } catch (Exception error) { ShowError(error); } }, dispatcher);
        _autoTimer.Stop();
        _startupDiscoveryTimer = new(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) =>
        {
            _startupDiscoveryTimer!.Stop(); _startupDiscovery = false; UpdateDiscoveryDemand();
        }, dispatcher);
        _startupDiscoveryTimer.Stop();
        _discoverySearchTimer = new(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) =>
        {
            _discoverySearchTimer!.Stop(); _searchSettled = true; Notify(nameof(DiscoveryEmptyTitle));
        }, dispatcher);
        _discoverySearchTimer.Stop();
        StopCommand = new(() => StopAsync(), ShowError, () => !_disposing && !IsStopping && (_snapshot.IsActive || Session.NeedsCleanup));
        ReconnectCommand = new(() => _snapshot.Receiver is { } receiver ? ToggleAsync(receiver) : Task.CompletedTask, ShowError, () => CanReconnect);
        MuteCommand = new(async () => { await Session.SetMutedAsync(!Session.Muted); Notify(nameof(Muted)); Notify(nameof(MuteLabel)); }, ShowError);
        MergeManualReceivers();
        RefreshLatencyChoices();
    }
    public void Start()
    {
        _startup = StartAsync();
    }
    public Task Startup => _startup;
    internal async Task CheckUpdatesAtStartupAsync()
    {
        if (_closing || !_settings.CheckUpdatesOnStartup) return;
        try { await Updates.CheckAsync(); }
        catch (Exception error) { AppPaths.Log("Startup update check failed: " + error); }
    }
    private async Task StartAsync()
    {
        // Recovery does not display UI and runs before settings/lifecycle locks.
        if (_recovery is not null)
        {
            try { await _recovery.InitializeRecoveryAsync(); }
            catch (Exception error) { RecoveryFailed(error); }
            RefreshRecoveryDisplay();
        }
        if (_closing) return;
        await _settingsGate.WaitAsync();
        try
        {
            if (_store is SettingsStore { LoadWarning: { } warning }) Notice = warning;
            try { _defaultEndpoint = await _audio.GetDefaultEndpointIdAsync(); }
            catch (Exception error) { ShowError(error); }
            if (_closing) return;
            try { await _autostart.SetAsync(_settings.StartAtLogin); }
            catch (Exception error) { ShowError(error); }
            await MigrateEndpointNameAsync();
        }
        catch (Exception error) { ShowError(error); }
        finally { _settingsGate.Release(); }
        if (_closing) return;
        _started = true;
        _startupDiscovery = _settings.AutoConnectOnDiscover || _settings.Receivers.Values.Any(o => o.AutoConnect == true && !o.Hidden);
        if (_startupDiscovery) _startupDiscoveryTimer.Start();
        UpdateDiscoveryDemand();
        RefreshReceivers(); ScheduleAutoConnect();
    }
    public void SetPanelVisible(bool visible) { _panelVisible = visible; UpdateDiscoveryDemand(); }
    public void SetReceiversPageVisible(bool visible) { _receiversPageVisible = visible; UpdateDiscoveryDemand(); }
    private void UpdateDiscoveryDemand()
    {
        if (!_started || _closing || _resetting) return;
        var requested = _panelVisible || _receiversPageVisible || _startupDiscovery || _snapshot.IsActive && _snapshot.Receiver?.IsSoftwareGroup == true;
        if (requested == _discoveryRequested) return;
        _discoveryRequested = requested;
        if (requested)
        {
            _searchSettled = false; _discoverySearchTimer.Stop(); _discoverySearchTimer.Start(); try { _discovery.Start(); } catch (Exception error) { ShowError(error); }
        }
        else { _discoverySearchTimer.Stop(); try { _discovery.Stop(); } catch (Exception error) { ShowError(error); } }
        Notify(nameof(DiscoveryEmptyTitle));
    }
    private void EngineChanged() => _dispatcher.BeginInvoke(() =>
    {
        if (_closing) return;
        if (EngineReady) EngineVersion = _engine!.Version;
        Notify(nameof(EngineReady)); Notify(nameof(EngineFailed)); Notify(nameof(EngineMessage));
        RetryEngineCommand.Refresh();
        Notify(nameof(CanReconnect)); ReconnectCommand.Refresh();
        foreach (var row in Receivers) row.Refresh();
        CatalogChanged?.Invoke();
        if (EngineReady) ScheduleAutoConnect();
    });
    private void RecoveryChanged() => _dispatcher.BeginInvoke(() => { if (!_closing) RefreshRecoveryDisplay(); });
    private void RefreshRecoveryDisplay()
    {
        Notify(nameof(MuteReady)); Notify(nameof(HasMuteRecovery)); Notify(nameof(MuteRecovery)); Notify(nameof(MuteRecoveryMessage));
        ReviewMuteRecoveryCommand.Refresh();
        Notify(nameof(CanReconnect)); ReconnectCommand.Refresh();
        foreach (var row in Receivers) row.Refresh();
        CatalogChanged?.Invoke();
        if (MuteReady && !_closing) ScheduleAutoConnect();
    }
    private void RecoveryFailed(Exception error)
    {
        AppPaths.Log(error.ToString()); _recoveryError = error.Message; RefreshRecoveryDisplay();
    }
    public async Task RefreshMuteRecoveryAsync()
    {
        if (_closing || _recovery is null) return;
        await _recovery.RefreshRecoveryAsync(); _recoveryError = null; RefreshRecoveryDisplay();
    }
    public async Task ResolveMuteRecoveryAsync(long revision, MuteRecoveryEntry entry, MuteRecoveryChoice choice)
    {
        if (_closing || _recovery is null) return;
        await _recovery.ResolveRecoveryAsync(revision, entry.Owner, entry.Generation, entry.EndpointId, choice);
        _recoveryError = null; RefreshRecoveryDisplay();
    }
    public async Task ArchiveMuteRecoveryAsync(long revision)
    {
        if (_closing || _recovery is null) return;
        await _recovery.ArchiveUnrecognizedRecoveryAsync(revision); _recoveryError = null; RefreshRecoveryDisplay();
    }
    private async Task MigrateEndpointNameAsync()
    {
        if (_settings.CaptureMode != "endpoint" || string.IsNullOrWhiteSpace(_settings.CaptureEndpoint)) return;
        try
        {
            var selected = _settings.CaptureEndpoint;
            var endpoints = await Endpoints.GetAsync();
            if (_settings.CaptureEndpoint != selected || _closing) return;
            if (endpoints.Any(e => e.Id == _settings.CaptureEndpoint)) return;
            var matches = endpoints.Where(e => e.Name == _settings.CaptureEndpoint).ToArray();
            if (matches.Length == 1) _settings.CaptureEndpoint = matches[0].Id;
            else Notice = L.Get("The previous capture endpoint is unavailable. Select another in Settings → Audio capture.");
        }
        catch (Exception error) { ShowError(error); }
    }
    private void OnNonNamePropertyChanged()
    {
        // Windows can notify concurrently. Post once per batch, even during a long burst.
        if (Interlocked.Exchange(ref _propertyPending, 1) != 0) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (!_closing && _propertyRetry.IsCompleted) _propertyRetry = RetryRecoveryOnPropertiesAsync();
        }, DispatcherPriority.Background);
    }
    private async Task RetryRecoveryOnPropertiesAsync()
    {
        if (_audio is not AudioService audio) return;
        while (!_closing && Volatile.Read(ref _propertyPending) != 0)
        {
            // A fixed window cannot be postponed by continuous notifications.
            await Task.Delay(200);
            Interlocked.Exchange(ref _propertyPending, 0);
            if (_closing || _resetting) continue;
            try
            {
                if (await audio.NeedsRecoveryAsync()) await OnEndpointsChangedAsync(recoveryOnly: true);
            }
            catch (Exception error) { RecoveryFailed(error); }
        }
    }
    private async Task OnEndpointsChangedAsync(bool recoveryOnly)
    {
        if (_closing || _resetting) return;
        var intent = _playIntent;
        await _settingsGate.WaitAsync();
        try
        {
            if (_closing || _resetting) return;
            if (recoveryOnly && !HasMuteRecovery) return;
            if (!recoveryOnly)
            {
                var next = await _audio.GetDefaultEndpointIdAsync();
                if (_closing || _resetting) return;
                if (!IsStopping && intent == _playIntent && _settings.CaptureMode == "loopback" && next != _defaultEndpoint && _snapshot.IsActive && _snapshot.State != PlaybackState.Pairing && _snapshot.Receiver is { } receiver) await Session.StartAsync(receiver, _settings.Clone());
                _defaultEndpoint = next;
            }
            if (!_snapshot.IsActive) await _audio.RestoreAsync();
        }
        catch (Exception error) { ShowError(error); }
        finally { _settingsGate.Release(); }
        try { await RefreshMuteRecoveryAsync(); } catch (Exception error) { RecoveryFailed(error); }
    }
    private async void OnDiscovered(IReadOnlyList<Receiver> list)
    {
        try
        {
            if (_closing || _resetting) return;
            await _settingsGate.WaitAsync();
            try
            {
                if (_closing || _resetting) return;
                await ReconcileDiscoveryAsync(list);
            }
            finally { _settingsGate.Release(); if (_volumeDirty && !_closing) { _volumeTimer.Stop(); _volumeTimer.Start(); } }
        }
        catch (Exception error) { ShowError(error); }
        finally { EndEligibilityChange(); }
    }
    private void BeginEligibilityChange()
    {
        Interlocked.Increment(ref _pendingEligibility);
        Interlocked.Increment(ref _eligibilityRevision);
    }
    private void EndEligibilityChange()
    {
        if (Interlocked.Decrement(ref _pendingEligibility) != 0) return;
        _eligibilitySettled?.TrySetResult();
        _eligibilitySettled = null;
        ScheduleAutoConnect();
    }
    private async Task ReconcileDiscoveryAsync(IReadOnlyList<Receiver> list)
    {
        await MigrateMixedGroupsAsync(list);
        var currentSnapshot = Session.Snapshot;
        var discoverySession = currentSnapshot;
        var originalSettings = _settings.Clone();
        var reconciliation = ReceiverCatalog.Reconcile(list, _settings, currentSnapshot.Receiver?.Id);
        if (!SettingsMerge.Equal(_settings, reconciliation.Settings))
        {
            var revision = _editRevision;
            await SaveSettingsAsync(reconciliation.Settings, reconciliation.NeedsBackup);
            var live = _settings.Clone(); var baseline = originalSettings.Clone();
            ReceiverCatalog.ApplyMigrations(live, reconciliation.Migrations, currentSnapshot.Receiver?.Id);
            ReceiverCatalog.ApplyMigrations(baseline, reconciliation.Migrations, currentSnapshot.Receiver?.Id);
            _settings = SettingsMerge.Merge(baseline, live, reconciliation.Settings);
            _volumeDirty = revision != _editRevision;
            Notify(nameof(Settings)); SettingsChanged?.Invoke();
            var migrated = reconciliation.Migrations.Where(p => p.Key != p.Value && (originalSettings.Receivers.ContainsKey(p.Key) || currentSnapshot.Receiver?.Id == p.Key)).ToArray();
            if (migrated.Length > 0) AppPaths.Log("Receiver identity migrated: " + System.Text.Json.JsonSerializer.Serialize(migrated));
        }
        ReceiverMigrations = reconciliation.Migrations;
        list = reconciliation.Receivers;
        var before = AllReceivers;
        var discovered = list.ToDictionary(r => r.Id);
        foreach (var previous in before.Where(r => !r.IsManual))
            if (ReceiverMigrations.TryGetValue(previous.Id, out var target) && previous.Id != target && discovered.TryGetValue(target, out var promoted))
                AppPaths.Log("Receiver identity upgraded: " + System.Text.Json.JsonSerializer.Serialize(new { OldId = previous.Id, NewId = target, promoted.Address, promoted.Port, promoted.DeviceId, promoted.Model, promoted.StereoId,
                    Reason = ReceiverIdentity.IsBroadcast(previous.Id) ? "confirmed_broadcast_alias" : "unique_endpoint" }));
        foreach (var key in _known.Keys.ToArray())
            if (!_known[key].IsManual && (ReceiverMigrations.TryGetValue(key, out var target) && target != key || ReceiverCatalog.IsCoveredMember(key, list))) _known.Remove(key);
        foreach (var id in _autoAttempted.ToArray())
            if (ReceiverMigrations.TryGetValue(id, out var target) && id != target) { _autoAttempted.Remove(id); _autoAttempted.Add(target); }
        foreach (var key in _known.Keys.ToArray())
            if (!_known[key].IsManual && !discovered.ContainsKey(key))
            {
                if (_settings.DiscoveryInterfaceId.Length > 0) _known.Remove(key);
                else _known[key] = _known[key] with { Online = false };
            }
        foreach (var receiver in list)
        {
            var previous = before.Where(r => !r.IsManual && ReceiverMigrations.GetValueOrDefault(r.Id, r.Id) == receiver.Id)
                .OrderByDescending(r => r.Online).ThenByDescending(r => r.Complete).FirstOrDefault();
            if (previous is null || !previous.Online || !previous.Complete && receiver.Complete) _autoAttempted.Remove(receiver.Id);
            _known[receiver.Id] = receiver;
        }
        MergeManualReceivers();
        if (!CatalogEqual(before, AllReceivers)) { RefreshReceivers(); CatalogChanged?.Invoke(); }
        currentSnapshot = Session.Snapshot;
        if (currentSnapshot.Receiver is { IsManual: false } current)
        {
            var id = ReceiverMigrations.GetValueOrDefault(current.Id, current.Id);
            if (current.IsSoftwareGroup)
            {
                var resolved = SoftwareStereo.Resolve(_known.Values, _settings).FirstOrDefault(r => r.Id == id);
                if (resolved?.Members.Any(m => m.IsGroup ? resolved.GroupMode != "multi_room" : m.StereoId.Length > 0) == true)
                {
                    if (await Session.StopForDiscoveryConflictAsync(discoverySession))
                        ShowError(new IOException(L.Get("Stereo groups require two distinct independent receivers.")));
                    return;
                }
                if (resolved is { Online: true, Complete: true }) discovered[id] = resolved;
            }
            // Discovery snapshots can be incomplete while scanning or suspended.
            // The transport health checks own disconnect detection during playback.
            if (currentSnapshot.State != PlaybackState.Pairing && discovered.TryGetValue(id, out var next) && next.Complete)
                await Session.RefreshReceiverAsync(next, discoverySession, ReceiverMigrations);
        }
        ScheduleAutoConnect();
    }
    /// <summary>
    /// Acknowledge the current group invariant while preserving saved pairs.
    /// Incompatible pairs stay visible and can only be split by the user.
    /// </summary>
    private async Task MigrateMixedGroupsAsync(IReadOnlyList<Receiver> catalog)
    {
        if (_store is not SettingsStore store || !store.MixedGroupMigrationPending) return;
        var report = MixedGroupMigration.Apply(_settings, catalog, AppPaths.Log);
        if (MixedGroupMigration.IsSettled(_settings))
        {
            await store.CompleteMixedGroupMigrationAsync(_settings);
            Notify(nameof(Settings)); SettingsChanged?.Invoke();
        }
        else if (report.Changed)
        {
            await SaveSettingsAsync(_settings);
            Notify(nameof(Settings)); SettingsChanged?.Invoke();
        }
    }
    private void MergeManualReceivers()
    {
        var ids = _settings.ManualReceivers.Select(r => r.Id).ToHashSet();
        foreach (var key in _known.Where(p => p.Value.IsManual && !ids.Contains(p.Key)).Select(p => p.Key).ToArray()) _known.Remove(key);
        foreach (var manual in _settings.ManualReceivers)
            _known[manual.Id] = new(manual.Id, manual.Name, manual.Host, manual.Port) { IsManual = true };
    }
    private static bool CatalogEqual(IReadOnlyList<Receiver> left, IReadOnlyList<Receiver> right)
        => left.Count == right.Count && left.Zip(right).All(p => ReceiverEqual(p.First, p.Second));
    internal static bool ReceiverEqual(Receiver left, Receiver right)
        => (left with { Members = Array.Empty<Receiver>(), Codecs = Array.Empty<byte>(), Aliases = Array.Empty<string>() }) == (right with { Members = Array.Empty<Receiver>(), Codecs = Array.Empty<byte>(), Aliases = Array.Empty<string>() })
            && left.Codecs.SequenceEqual(right.Codecs) && left.Aliases.SequenceEqual(right.Aliases) && CatalogEqual(left.Members, right.Members);
    private void RefreshReceivers()
    {
        var active = Session.Snapshot;
        var cleanupId = Session.NeedsCleanup ? active.Receiver?.Id : null;
        IEnumerable<Receiver> catalog = AllReceivers;
        if ((active.IsActive || cleanupId is not null) && active.Receiver is { } current && catalog.All(r => r.Id != current.Id))
            catalog = catalog.Append(current with { Online = false });
        var visible = catalog.Where(r => r.Id == cleanupId
            || (r.Online || active.IsActive && r.Id == active.Receiver?.Id) && !_settings.ReadOptions(r.Id).Hidden).ToList();
        foreach (var row in Receivers.Where(row => visible.All(r => r.Id != row.Receiver.Id)).ToArray()) Receivers.Remove(row);
        for (var i = 0; i < visible.Count; i++)
        {
            var row = Receivers.FirstOrDefault(r => r.Receiver.Id == visible[i].Id);
            if (row is null) { row = new(this, visible[i]); Receivers.Insert(i, row); }
            else { row.Receiver = visible[i]; var previous = Receivers.IndexOf(row); if (previous != i) Receivers.Move(previous, i); }
            row.Refresh();
        }
        Notify(nameof(AllReceivers));
        Notify(nameof(CanReconnect)); ReconnectCommand.Refresh();
    }
    private void SessionChanged(SessionSnapshot snapshot) => _dispatcher.BeginInvoke(() => ApplySessionSnapshot(snapshot));
    private void ApplySessionSnapshot(SessionSnapshot snapshot)
    {
        if (_disposing || !ReferenceEquals(snapshot, Session.Snapshot)) return;
        var title = StatusTitle; var detail = StatusDetail; var errors = ErrorDetails; var hint = ActionHint;
        var previous = _snapshot;
        _snapshot = snapshot;
        RememberSessionVolume(snapshot);
        SyncSystemVolume(snapshot);
        if (Session.RequiresManualReconnect) _autoSuppressed = true;
        RefreshGlobalLatency();
        Notify(nameof(Snapshot)); Notify(nameof(LatencyDetail)); Notify(nameof(PanelStatusDetail));
        // These getters can already see cleanup ownership before the dispatcher receives the error.
        var needsCleanup = Session.NeedsCleanup;
        if (needsCleanup || title != StatusTitle) Notify(nameof(StatusTitle));
        if (needsCleanup || detail != StatusDetail) Notify(nameof(StatusDetail));
        if (errors != ErrorDetails) Notify(nameof(ErrorDetails));
        if (hint != ActionHint) Notify(nameof(ActionHint));
        if (needsCleanup || previous.State != snapshot.State || previous.Receiver?.Id != snapshot.Receiver?.Id)
        {
            RefreshReceivers();
            StopCommand.Refresh();
            UpdateDiscoveryDemand();
        }
        foreach (var row in Receivers) row.Refresh();
        if (_monitorVisible) RefreshMonitor();
    }
    public void SetMonitorVisible(bool visible)
    {
        _monitorVisible = visible;
        if (visible) RefreshMonitor();
    }
    private void RefreshMonitor()
    {
        var values = new Dictionary<string, string>
        {
            [nameof(MonitorLatency)] = MonitorLatency, [nameof(MonitorQueue)] = MonitorQueue,
            [nameof(MonitorUnderruns)] = MonitorUnderruns, [nameof(MonitorDrops)] = MonitorDrops,
            [nameof(MonitorPaddedFrames)] = MonitorPaddedFrames, [nameof(MonitorFullyPaddedPackets)] = MonitorFullyPaddedPackets,
            [nameof(MonitorRate)] = MonitorRate, [nameof(MonitorStreamRate)] = MonitorStreamRate,
            [nameof(MonitorChain)] = MonitorChain,
            [nameof(MonitorRecoveries)] = MonitorRecoveries,
            [nameof(MonitorSkipped)] = MonitorSkipped, [nameof(MonitorReconnects)] = MonitorReconnects,
            [nameof(MonitorSessionUptime)] = MonitorSessionUptime, [nameof(MonitorWarnings)] = MonitorWarnings,
            [nameof(MonitorLastFault)] = MonitorLastFault, [nameof(MonitorBeforeFault)] = MonitorBeforeFault
            , [nameof(MonitorNegotiated)] = MonitorNegotiated
        };
        foreach (var (name, value) in values)
            if (!_monitorValues.TryGetValue(name, out var previous) || previous != value) { _monitorValues[name] = value; Notify(name); }
        var members = _snapshot.Diagnostics?.Transport?.Members ?? [];
        foreach (var row in MonitorMembers.Where(r => members.All(m => m.Host != r.Host)).ToArray()) MonitorMembers.Remove(row);
        foreach (var member in members)
        {
            var row = MonitorMembers.FirstOrDefault(r => r.Host == member.Host);
            if (row is null) MonitorMembers.Add(new(member)); else row.Update(member);
        }
    }
    private Receiver? ReconnectTarget(Receiver selected)
    {
        if (_closing || _resetting || IsStopping || !EngineReady || !MuteReady || Session.NeedsCleanup
            || !Session.RequiresManualReconnect || _snapshot.State is not (PlaybackState.Error or PlaybackState.Preempted)
            || _snapshot.Receiver?.Id != selected.Id) return null;
        return ReceiverSelection.ResolveReconnect(selected, AllReceivers, ReceiverMigrations, _settings);
    }

    private async Task ReconnectAsync(Receiver selected)
    {
        if (ReconnectTarget(selected) is null) return;
        var expected = _snapshot;
        var revision = Volatile.Read(ref _eligibilityRevision);
        var explicitIntent = Session.CaptureAutomaticRequest().ExplicitIntent;
        var intent = ++_playIntent;
        // An update already underway when the user clicked can finish first.
        // A later update invalidates this click, even if it is still queued.
        if (Volatile.Read(ref _pendingEligibility) != 0)
            await (_eligibilitySettled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        if (intent != _playIntent || !StillEligible() || _closing || _resetting) return;
        await FlushVolumeAsync();
        await _settingsGate.WaitAsync();
        try
        {
            if (intent != _playIntent || !StillEligible() || ReconnectTarget(selected) is null) return;
            var endpoint = _settings.CaptureMode == "loopback" ? await _audio.GetDefaultEndpointIdAsync() : _defaultEndpoint;
            if (intent != _playIntent || !StillEligible() || ReconnectTarget(selected) is not { } receiver) return;
            if (!await Session.TryReconnectAsync(expected, explicitIntent, receiver, _settings.Clone(), StillEligible)) return;
            if (_closing || intent != _playIntent || Session.CaptureAutomaticRequest().ExplicitIntent != explicitIntent) return;
            _defaultEndpoint = endpoint;
            _autoSuppressed = false;
            Notice = "";
            _autoAttempted.Add(receiver.Id);
            _settings.LastReceiverId = receiver.Id;
            VolumeChanged();
        }
        finally { _settingsGate.Release(); }
        await FlushVolumeAsync();

        bool StillEligible() => Volatile.Read(ref _pendingEligibility) == 0 && Volatile.Read(ref _eligibilityRevision) == revision;
    }

    public Task ToggleAsync(Receiver receiver) => ToggleAsync(receiver, SessionStartIntent.Manual);
    private async Task ToggleAsync(Receiver receiver, SessionStartIntent startIntent)
    {
        if (startIntent == SessionStartIntent.Automatic)
        {
            await StartAutomaticAsync(receiver);
            return;
        }
        Session.InvalidateAutomaticRequests();
        if (IsStopping) return;
        if (_snapshot.IsActive && _snapshot.Receiver?.Id == receiver.Id) { await StopAsync(); return; }
        if (!MuteReady) return;
        if (_closing || _resetting || !EngineReady || Session.NeedsCleanup) return;
        // Both the Reconnect button and Play on the same row resume an ownership failure.
        if (Session.RequiresManualReconnect && _snapshot.Receiver?.Id == receiver.Id)
        {
            await ReconnectAsync(receiver);
            return;
        }
        receiver = ReceiverSelection.ResolvePlayback(receiver, AllReceivers)
            ?? throw new InvalidOperationException(L.Get("The receiver selection is ambiguous."));
        var intent = ++_playIntent;
        await FlushVolumeAsync();
        await _settingsGate.WaitAsync();
        try
        {
            if (_closing || _resetting || IsStopping || intent != _playIntent || !EngineReady || !MuteReady || Session.NeedsCleanup) return;
            if (_settings.CaptureMode == "loopback") _defaultEndpoint = await _audio.GetDefaultEndpointIdAsync();
            if (_closing || _resetting || IsStopping || intent != _playIntent) return;
            _autoSuppressed = false;
            Notice = "";
            _autoAttempted.Add(receiver.Id);
            await Session.StartAsync(receiver, _settings.Clone());
            if (intent != _playIntent) return;
            _settings.LastReceiverId = receiver.Id;
            VolumeChanged();
        }
        finally { _settingsGate.Release(); }
        await FlushVolumeAsync();
    }
    public Task StopAsync(bool userInitiated = true)
    {
        if (userInitiated) _autoSuppressed = true;
        if (_stopTask is not null) return _stopTask;
        if (_disposing) return Task.CompletedTask;
        ++_playIntent;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopTask = completion.Task;
        IsStopping = true; RefreshStopUi();
        _ = StopCoreAsync(completion);
        return completion.Task;
    }
    private async Task StopCoreAsync(TaskCompletionSource completion)
    {
        Exception? failure = null;
        try { await Session.StopAsync(); }
        catch (Exception error) { failure = error; }
        finally
        {
            ApplySessionSnapshot(Session.Snapshot);
            IsStopping = false; _stopTask = null; RefreshStopUi();
        }
        if (failure is null) completion.TrySetResult(); else completion.TrySetException(failure);
    }
    private void RefreshStopUi()
    {
        Notify(nameof(IsStopping)); Notify(nameof(StatusTitle)); Notify(nameof(StatusDetail)); Notify(nameof(PanelStatusDetail)); Notify(nameof(CanReconnect));
        RefreshGlobalLatency(); StopCommand.Refresh(); ReconnectCommand.Refresh();
        foreach (var row in Receivers) row.Refresh();
    }
    private void ScheduleAutoConnect() { _autoTimer.Stop(); if (!_closing && !_resetting) _autoTimer.Start(); }
    private async Task SaveSettingsAsync(AppSettings settings, bool? identityBackup = null)
    {
        var warning = (_store as SettingsStore)?.LoadWarning;
        if (identityBackup is { } backup) await _store.SaveReceiverIdentityAsync(settings, backup);
        else await _store.SaveAsync(settings);
        if (warning is not null && Notice == warning && _store is SettingsStore store && store.LoadWarning != warning)
            Notice = store.LoadWarning ?? "";
    }
    internal async Task TryAutoConnectAsync()
    {
        if (_closing || _resetting || IsStopping || Session.NeedsCleanup || Session.RequiresManualReconnect || !EngineReady || _autoSuppressed || Session.Snapshot.IsActive) return;
        var eligible = AllReceivers.Where(r => r.Online && r.Complete && !_autoAttempted.Contains(r.Id) && !_settings.ReadOptions(r.Id).Hidden && (_settings.ReadOptions(r.Id).AutoConnect ?? _settings.AutoConnectOnDiscover));
        var receiver = eligible.OrderByDescending(r => r.Id == _settings.LastReceiverId).FirstOrDefault();
        if (receiver is not null) await ToggleAsync(receiver, SessionStartIntent.Automatic);
    }
    private async Task<bool> StartAutomaticAsync(Receiver selected, bool explicitRetry = false)
    {
        var request = Session.CaptureAutomaticRequest();
        var revision = Volatile.Read(ref _eligibilityRevision);
        await FlushVolumeAsync();
        await _settingsGate.WaitAsync();
        try
        {
            if (_closing || _resetting || IsStopping || !EngineReady || (!explicitRetry && _autoSuppressed) || !StillEligible()) return false;
            var id = ReceiverIdentity.Resolve(ReceiverMigrations.GetValueOrDefault(selected.Id, selected.Id), _settings.ReceiverAliases);
            var candidate = AllReceivers.FirstOrDefault(receiver => receiver.Id == id);
            if (candidate is not { Complete: true, Online: true } || (!explicitRetry && _autoAttempted.Contains(candidate.Id))) return false;
            var options = _settings.ReadOptions(candidate.Id);
            if (options.Hidden || !(options.AutoConnect ?? _settings.AutoConnectOnDiscover)) return false;
            var endpoint = _settings.CaptureMode == "loopback" ? await _audio.GetDefaultEndpointIdAsync() : _defaultEndpoint;
            if (!await Session.TryStartAutomaticAsync(request, candidate, _settings.Clone(), StillEligible)) return false;
            if (explicitRetry)
            {
                // A later manual Stop invalidates this attempt even if the
                // automatic start completed before its continuation ran.
                if (Session.CaptureAutomaticRequest().ExplicitIntent != request.ExplicitIntent) return false;
                _autoSuppressed = false;
            }
            _defaultEndpoint = endpoint;
            _autoAttempted.Add(candidate.Id);
            _settings.LastReceiverId = candidate.Id;
            VolumeChanged();

            bool StillEligible() => Volatile.Read(ref _pendingEligibility) == 0 && Volatile.Read(ref _eligibilityRevision) == revision;
        }
        finally { _settingsGate.Release(); }
        await FlushVolumeAsync();
        return true;
    }

    // Commands are invoked on the UI dispatcher; all playback admission and
    // cleanup still go through SessionController and the existing settings gate.
    internal async Task<LocalControlReply> ControlAsync(LocalControlCommand command)
    {
        LocalControlReply Reply(bool ok, string result)
        {
            var snapshot = Session.Snapshot;
            var last = snapshot.IsActive ? snapshot.Metrics?.LastAudioQpcNs : null;
            var now = (ulong)(System.Diagnostics.Stopwatch.GetTimestamp() * (1_000_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
            ulong? idle = last is > 0 && now >= last.Value ? (now - last.Value) / 1_000_000 : null;
            return new(ok, result, snapshot.State.ToString().ToLowerInvariant(), snapshot.Receiver?.Id,
                snapshot.IsActive, IsStopping, last.HasValue ? last.Value != 0 : null, idle);
        }

        if (command == LocalControlCommand.Status) return Reply(true, "status");
        if (_closing || _resetting) return Reply(false, "closing");
        if (command == LocalControlCommand.Disconnect)
        {
            await StopAsync();
            var stopped = !Session.Snapshot.IsActive && !Session.NeedsCleanup;
            return Reply(stopped, stopped ? "disconnected" : "not_disconnected");
        }
        if (command != LocalControlCommand.Connect) return Reply(false, "invalid_command");
        if (Session.Snapshot.IsActive) return Reply(true, "already_active");
        if (IsStopping || !EngineReady || !MuteReady || Session.NeedsCleanup || Session.RequiresManualReconnect)
            return Reply(false, "not_ready");
        var lastId = _settings.LastReceiverId;
        if (string.IsNullOrEmpty(lastId)) return Reply(false, "no_last_receiver");
        var id = ReceiverIdentity.Resolve(ReceiverMigrations.GetValueOrDefault(lastId, lastId), _settings.ReceiverAliases);
        var receiver = AllReceivers.FirstOrDefault(r => r.Id == id);
        if (receiver is not { Online: true, Complete: true }) return Reply(false, "receiver_unavailable");
        var options = _settings.ReadOptions(receiver.Id);
        if (options.Hidden || !(options.AutoConnect ?? _settings.AutoConnectOnDiscover))
            return Reply(false, "auto_connect_disabled");
        // An explicit retry authorizes only this attempt to the last configured
        // receiver. Ownership checks still prevent interrupting other playback.
        Session.InvalidateAutomaticRequests();
        var accepted = await StartAutomaticAsync(receiver, explicitRetry: true);
        return Reply(accepted, accepted ? "accepted" : "not_admitted");
    }

    public DeviceVolumeState ReceiverVolume(string id) => _snapshot.State is PlaybackState.Streaming or PlaybackState.Standby
        ? _snapshot.Receiver?.IsSoftwareGroup == true ? _snapshot.MemberVolumes?.GetValueOrDefault(id) ?? new() : _snapshot.Receiver?.Id == id ? _snapshot.DeviceVolume ?? new() : new() : new();
    public async Task ToggleReceiverMuteAsync(string id)
    {
        var volume = ReceiverVolume(id);
        if (!volume.Available) return;
        if (volume.Display == 0)
        {
            if (volume.LastNonZero is { } restore) await Session.SetDeviceVolumeAsync(id, restore);
        }
        else await Session.SetDeviceVolumeAsync(id, 0);
    }
    public Task SetReceiverVolumeAsync(string id, int value)
    {
        RememberDeviceVolume(id, value);
        return Session.SetDeviceVolumeAsync(id, value);
    }
    /// <summary>
    /// Remember the last confirmed device volume so the next session can restore
    /// it before streaming starts. Zero is the mute state, not a volume, and
    /// never overwrites the last audible level.
    /// </summary>
    private void RememberSessionVolume(SessionSnapshot snapshot)
    {
        if (snapshot.State is not (PlaybackState.Streaming or PlaybackState.Standby)) return;
        if (snapshot.Receiver is { IsSoftwareGroup: true })
        {
            if (snapshot.MemberVolumes is not { } members) return;
            foreach (var (id, state) in members)
                if (state.Status == "confirmed") RememberDeviceVolume(id, state.Actual);
            return;
        }
        if (snapshot.Receiver is { } receiver && snapshot.DeviceVolume is { Status: "confirmed" } volume)
            RememberDeviceVolume(receiver.Id, volume.Actual);
    }
    private void RememberDeviceVolume(string id, int? value)
    {
        if (_closing || _resetting || value is not > 0) return;
        if (_snapshot.State is not (PlaybackState.Streaming or PlaybackState.Standby)) return;
        if (_snapshot.Receiver is not { } receiver) return;
        var active = receiver.IsSoftwareGroup ? _snapshot.MemberVolumes?.ContainsKey(id) == true : receiver.Id == id;
        if (!active || _settings.ReadOptions(id).LastVolume == value) return;
        _settings.Options(id).LastVolume = value;
        VolumeChanged();
    }
    /// <summary>
    /// Follow the Windows volume: every change of the default playback device's
    /// volume sets the active receiver's hardware volume to the same level.
    /// </summary>
    private void OnSystemVolumeChanged(int level) => _dispatcher.BeginInvoke(() =>
    {
        if (_closing) return;
        _systemVolumeLevel = level;
        if (!_settings.FollowSystemVolume) return;
        // Throttle rather than debounce, so HomePod follows while the knob is still turning.
        if (!_systemVolumeTimer.IsEnabled) _systemVolumeTimer.Start();
    });
    private void ApplySystemVolume()
    {
        if (_closing || _resetting || !_settings.FollowSystemVolume || _systemVolumeLevel is not { } level) return;
        foreach (var id in SystemVolume.Targets(_snapshot, level)) _ = SetFollowedVolumeAsync(id, level);
    }
    private async Task SetFollowedVolumeAsync(string id, int level)
    {
        try { await SetReceiverVolumeAsync(id, level); }
        catch (Exception error) { AppPaths.Log("System volume follow failed: " + error); }
    }
    // A new session, or a setting that was just turned on, takes the current
    // Windows volume once the receiver accepts volume changes.
    private void SyncSystemVolume(SessionSnapshot snapshot)
    {
        if (!SystemVolume.Ready(snapshot)) { _systemVolumeSynced = false; return; }
        if (_systemVolumeSynced || !_settings.FollowSystemVolume || _systemVolume is null) return;
        _systemVolumeSynced = true;
        _ = ReadSystemVolumeAsync();
    }
    private async Task ReadSystemVolumeAsync()
    {
        try
        {
            if (await _systemVolume!.GetSystemVolumeAsync() is not { } level || _closing) return;
            _systemVolumeLevel = level;
            ApplySystemVolume();
        }
        catch (Exception error) { AppPaths.Log("System volume read failed: " + error); }
    }
    private void VolumeChanged() { _editRevision++; _volumeDirty = true; _volumeTimer.Stop(); if (!_closing) _volumeTimer.Start(); }
    public async Task FlushVolumeAsync()
    {
        _volumeTimer.Stop();
        if (_resetting || _resetCompleted || !_volumeDirty) return;
        await _settingsGate.WaitAsync();
        var saved = false;
        try
        {
            if (_resetting || _resetCompleted || !_volumeDirty) return;
            var current = _settings.Clone();
            var revision = _editRevision;
            using (UiPerformance.Measure("settings.persist")) await SaveSettingsAsync(current);
            saved = true;
            if (revision == _editRevision) _volumeDirty = false;
            await Session.UpdateSettingsAsync(current);
        }
        finally { _settingsGate.Release(); if (saved && _volumeDirty && !_closing) { _volumeTimer.Stop(); _volumeTimer.Start(); } }
    }
    public async Task<SettingsApplyResult> ApplyAsync(AppSettings baseline, AppSettings draft, Action<string>? progress = null)
    {
        if (_closing || _resetting) throw new InvalidOperationException(L.Get("The application is closing."));
        var explicitIntent = Session.CaptureAutomaticRequest().ExplicitIntent;
        baseline = baseline.Clone(); draft = draft.Clone();
        _volumeTimer.Stop();
        BeginEligibilityChange();
        using (UiPerformance.Measure("apply.queue")) await _settingsGate.WaitAsync();
        try
        {
            // Quit waits for an Apply accepted above, including one queued behind a volume save.
            // A reset or final disposal still invalidates the draft.
            if (_disposing || _resetting || _resetCompleted) throw new InvalidOperationException(L.Get("The application is closing."));
            _volumeTimer.Stop();
            ReceiverCatalog.ApplyMigrations(baseline, ReceiverMigrations, Session.Snapshot.Receiver?.Id);
            ReceiverCatalog.ApplyMigrations(draft, ReceiverMigrations, Session.Snapshot.Receiver?.Id);
            var before = _settings.Clone();
            var revision = _editRevision;
            AppSettings merged;
            using (UiPerformance.Measure("apply.merge")) merged = SettingsMerge.Merge(baseline, draft, before);
            if (merged.Validate() is { } validation) throw new InvalidOperationException(validation);
            progress?.Invoke(L.Get("Saving settings…"));
            if (merged.CaptureMode == "endpoint")
            {
                using (UiPerformance.Measure("apply.endpoints"))
                    if (!(await Endpoints.RefreshAsync()).Any(e => e.Id == merged.CaptureEndpoint))
                        throw new InvalidOperationException(L.Get("The selected capture endpoint is unavailable. Select another."));
            }
            if (merged.CaptureMode == "application" && !Applications.Supported) throw new InvalidOperationException(L.Get("Application capture requires Windows build 20348 or later. Use a virtual audio endpoint on this Windows version."));
            var changedAutostart = merged.StartAtLogin != before.StartAtLogin;
            using (UiPerformance.Measure("apply.persist"))
            {
                if (changedAutostart) await _autostart.SetAsync(merged.StartAtLogin);
                try { await SaveSettingsAsync(merged); }
                catch (Exception saveError)
                {
                    if (changedAutostart)
                        try { await _autostart.SetAsync(before.StartAtLogin); }
                        catch (Exception rollbackError) { throw new AggregateException(L.Get("Saving failed and startup settings could not be restored."), saveError, rollbackError); }
                    throw;
                }
            }
            using (UiPerformance.Measure("apply.ui"))
            {
                // A later explicit playback command takes precedence over this saved preference.
                if (!before.AutoConnectOnDiscover && merged.AutoConnectOnDiscover &&
                    explicitIntent == Session.CaptureAutomaticRequest().ExplicitIntent)
                {
                    _autoSuppressed = false;
                    _autoAttempted.Clear();
                }
                // Preserve edits made in the panel while this snapshot was being saved.
                _settings = revision == _editRevision ? merged.Clone() : SettingsMerge.Merge(before, _settings, merged);
                foreach (var removed in baseline.Receivers.Keys.Except(draft.Receivers.Keys)) _settings.Receivers.Remove(removed);
                _volumeDirty = revision != _editRevision;
                if (before.DiscoveryInterfaceId != _settings.DiscoveryInterfaceId) _discovery.SetInterface(_settings.DiscoveryInterfaceId);
                var oldCatalog = AllReceivers;
                MergeManualReceivers(); RefreshReceivers();
                RefreshLatencyChoices();
                Notify(nameof(Settings)); Notify(nameof(MasterVolume)); Notify(nameof(LatencyMode));
                RefreshGlobalLatency();
                SettingsChanged?.Invoke();
                if (!CatalogEqual(oldCatalog, AllReceivers)) CatalogChanged?.Invoke();
            }
            // Quit waits for the accepted save, but must not start another worker.
            if (_closing) return new(merged, null);
            progress?.Invoke(L.Get("Updating audio…"));
            string? audioError = null;
            try
            {
                using (UiPerformance.Measure("apply.session"))
                {
                    if (!Session.NeedsCleanup && Session.Snapshot.Receiver is { IsSoftwareGroup: true } active)
                    {
                        var previousGroup = before.SoftwareGroups.FirstOrDefault(g => g.Id == active.Id);
                        var nextGroup = merged.SoftwareGroups.FirstOrDefault(g => g.Id == active.Id);
                        // Only an explicit membership edit adopts the current catalog here.
                        // Hot settings must retain working addresses through discovery loss.
                        if (previousGroup is not null && nextGroup is not null && (previousGroup.LeftId != nextGroup.LeftId || previousGroup.RightId != nextGroup.RightId))
                        {
                            var next = AllReceivers.FirstOrDefault(r => r.Id == active.Id);
                            if (next is { Online: true, Complete: true }) await Session.UpdateReceiverAsync(next, merged);
                            else await Session.StopForRestartAsync();
                        }
                    }
                    await Session.UpdateSettingsAsync(merged);
                }
            }
            catch (Exception error) { audioError = L.Format("Settings saved, but audio could not be updated: {0}", error.Message); ShowError(new IOException(audioError, error)); }
            ScheduleAutoConnect();
            return new(merged, audioError);
        }
        finally { _settingsGate.Release(); EndEligibilityChange(); if (_volumeDirty && !_closing) { _volumeTimer.Stop(); _volumeTimer.Start(); } }
    }
    public void ShowError(Exception error) { AppPaths.Log(error.ToString()); Notice = error.Message; }
    public async Task ResetAsync()
    {
        if (_closing || _resetting) return;
        Session.InvalidateAutomaticRequests();
        _resetting = true;
        var acquired = false; var cleared = false; var oldStartup = _settings.StartAtLogin;
        try
        {
            _volumeTimer.Stop(); _autoTimer.Stop(); _startupDiscoveryTimer.Stop(); _discoverySearchTimer.Stop();
            _autoSuppressed = true; _startupDiscovery = false; _discoveryRequested = false; _discovery.Stop();
            RefreshGlobalLatency();
            await _settingsGate.WaitAsync(); acquired = true;
            await Session.StopAsync();
            await _audio.RestoreAsync();
            await _autostart.SetAsync(false);
            await _store.ResetAsync(); cleared = true;
            _settings = new(); _volumeDirty = false; _editRevision++;
            ReceiverMigrations = new Dictionary<string, string>(); _autoAttempted.Clear();
            _discovery.SetInterface(_settings.DiscoveryInterfaceId);
            _known.Clear(); MergeManualReceivers(); RefreshReceivers();
            RefreshLatencyChoices();
            Notify(nameof(Settings)); Notify(nameof(MasterVolume)); Notify(nameof(LatencyMode));
            _restart.Schedule();
            _resetCompleted = true;
            BeginShutdown();
            SettingsChanged?.Invoke(); CatalogChanged?.Invoke();
        }
        catch (Exception error)
        {
            if (!cleared)
                try { await _autostart.SetAsync(oldStartup); }
                catch (Exception rollback) { throw new AggregateException(L.Get("Reset failed and startup settings could not be restored."), error, rollback); }
            throw;
        }
        finally
        {
            if (acquired) _settingsGate.Release(); _resetting = false; RefreshGlobalLatency();
            if (!_closing) UpdateDiscoveryDemand();
        }
        ResetCompleted?.Invoke();
    }
    public string Diagnostics() => $"AirFlash {AppPaths.DisplayVersion} / WPF\n" + L.Format("Engine: {0}\nStatus: {1}\n{2}\nLocal p95: {3}\nQueue age: {4}\nUnderruns: {5}; drops: {6}\nEnd-to-end latency: not measured", EngineVersion, StatusTitle, StatusDetail, MonitorLatency, MonitorQueue, MonitorUnderruns, MonitorDrops)
        + "\n" + L.Format("Local padded output frames: {0}; wholly padded capture pulls: {1}", MonitorPaddedFrames, MonitorFullyPaddedPackets)
        + (ActionHint.Length > 0 ? "\n" + ActionHint : "") + "\n" + System.Text.Json.JsonSerializer.Serialize(_snapshot.Diagnostics, AppSettings.JsonOptions);
    /// <summary>Write the current engine's redacted diagnostic bundle into the log folder.</summary>
    public async Task<string> ExportDiagnosticsAsync()
    {
        var bundle = await DiagnosticExport.ComposeAsync(AppPaths.DisplayVersion, EngineVersion, Session).ConfigureAwait(false);
        var path = DiagnosticExport.Write(AppPaths.LogDirectory, bundle);
        AppPaths.Log($"Diagnostics exported to {path}");
        return path;
    }
    internal void BeginShutdown()
    {
        if (_closing) return;
        _closing = true;
        ++_playIntent;
        Session.BeginShutdown();
        _systemVolumeTimer.Stop();
        _volumeTimer.Stop(); _autoTimer.Stop(); _startupDiscoveryTimer.Stop(); _discoverySearchTimer.Stop();
        RefreshStopUi();
    }
    public ValueTask DisposeAsync() => new(_disposeTask ??= DisposeCoreAsync());
    private async Task DisposeCoreAsync()
    {
        _disposing = true;
        BeginShutdown();
        StopCommand.Refresh();
        if (_systemVolume is not null) _systemVolume.SystemVolumeChanged -= OnSystemVolumeChanged;
        Updates.Dispose(); _discovery.Dispose();
        if (_recovery is not null) _recovery.RecoveryChanged -= RecoveryChanged;
        if (_audio is AudioService windowsAudio) windowsAudio.NonNamePropertyChanged -= OnNonNamePropertyChanged;
        _nowPlayingStop.Cancel();
        await _nowPlayingWork;
        _nowPlayingStop.Dispose();
        if (_engine is not null) _engine.Changed -= EngineChanged;
        await _startup;
        await _propertyRetry;
        Endpoints.Dispose();
        try { await Endpoints.DrainAsync(); } catch (Exception error) { AppPaths.Log(error.ToString()); }
        await _settingsGate.WaitAsync(); _settingsGate.Release();
        try { await FlushVolumeAsync(); } catch (Exception error) { AppPaths.Log(error.ToString()); }
        if (_stopTask is { } stopping)
            try { await stopping; } catch (Exception error) { AppPaths.Log(error.ToString()); }
        try { await Session.DisposeAsync(); }
        finally
        {
            if (_audio is IAsyncDisposable disposable)
                try { await disposable.DisposeAsync(); }
                catch (Exception error) { AppPaths.Log("Local audio cleanup failed: " + error); }
        }
    }
}
public sealed record SettingsApplyResult(AppSettings Saved, string? AudioError)
{
    public bool AudioUpdated => AudioError is null;
}
public sealed class ReceiverViewModel : ObservableObject
{
    private readonly Dictionary<string, object?> _display = [];
    private readonly AppViewModel _app;
    public ObservableCollection<ReceiverViewModel> MemberVolumes { get; } = [];
    public Receiver Receiver { get; set; }
    public ReceiverViewModel(AppViewModel app, Receiver receiver)
    {
        _app = app; Receiver = receiver;
        ToggleCommand = new(() => app.ToggleAsync(Receiver), app.ShowError, () => CanPlay);
        MuteCommand = new(() => app.ToggleReceiverMuteAsync(Receiver.Id), app.ShowError, () => CanMute);
    }
    public string Name => Receiver.Name;
    public string Detail => Receiver.Detail;
    private DeviceVolumeState DeviceVolume => _app.ReceiverVolume(Receiver.Id);
    public int Volume { get => DeviceVolume.Display ?? 0; set { if (Volume != value && CanSetVolume) _ = SetVolumeAsync(value); } }
    private async Task SetVolumeAsync(int value)
    {
        try { await _app.SetReceiverVolumeAsync(Receiver.Id, value); }
        catch (Exception error) { _app.ShowError(error); }
    }
    public string VolumeText => DeviceVolume.Display is { } value ? $"{value}%" : "—";
    public string VolumeStatus => DeviceVolume.Status switch {
        "pending" => L.Get("Synchronizing…"), "unconfirmed" => L.Get("Volume not confirmed"),
        "unsynced" => L.Get("Volume not synchronized"), _ => "" };
    // The volume row renders fixed-size icons instead of status text so translations cannot wrap or add a row.
    public bool VolumeSyncing => DeviceVolume.Status == "pending";
    public bool VolumeWarning => DeviceVolume.Status is "unconfirmed" or "unsynced";
    public bool VolumeAlert => VolumeSyncing || VolumeWarning;
    public bool CanSetVolume => DeviceVolume.Available;
    public bool HasSingleVolume => !Receiver.IsSoftwareGroup;
    public bool ShowVolumeControls => !IsStopping && _app.Snapshot.Receiver?.Id == Receiver.Id
        && _app.Snapshot.State is PlaybackState.Streaming or PlaybackState.Standby;
    public bool CanMute => CanSetVolume && (!Muted || DeviceVolume.LastNonZero is > 0);
    public bool Muted => DeviceVolume.Display == 0;
    public string MuteLabel => Muted ? L.Get("Unmute") : L.Get("Mute");
    public bool Active => _app.Snapshot.IsActive && _app.Snapshot.Receiver?.Id == Receiver.Id;
    public bool IsStopping => _app.IsStopping && _app.Snapshot.Receiver?.Id == Receiver.Id;
    public bool NeedsDisconnect => Active || _app.Session.NeedsCleanup && _app.Snapshot.Receiver?.Id == Receiver.Id;
    public System.Windows.Input.ICommand PlaybackCommand => NeedsDisconnect ? _app.StopCommand : ToggleCommand;
    public bool CanPlay => !_app.IsStopping && !_app.Session.NeedsCleanup && (Active || !_app.IsClosing && _app.EngineReady && _app.MuteReady && Receiver.Online && Receiver.Complete);
    public string PlayHint => IsStopping ? L.Get("Disconnecting…") : NeedsDisconnect ? L.Get("Stop playback / disconnect") : L.Get("Play on this device");
    public string StateText => (NeedsDisconnect ? _app.StatusTitle : !Receiver.Online ? L.Get("Offline") : !Receiver.Complete ? (Receiver.GroupMode == "multi_room" ? L.Get("Waiting for other members") : L.Get("Waiting for the other member")) : L.Get("Disconnected")) + (Receiver.IsGroup ? $" · {Receiver.GroupDisplayMemberCount}/{(Receiver.IsSoftwareGroup && Receiver.GroupMode == "multi_room" ? Receiver.Members.Length : 2)}" : "");
    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand MuteCommand { get; }
    public void Refresh()
    {
        var members = Receiver.IsSoftwareGroup ? Receiver.Members.Select(_app.Settings.WithDisplayName).ToArray() : [];
        foreach (var row in MemberVolumes.Where(r => members.All(m => m.Id != r.Receiver.Id)).ToArray()) MemberVolumes.Remove(row);
        foreach (var member in members)
        { var row = MemberVolumes.FirstOrDefault(r => r.Receiver.Id == member.Id); if (row is null) MemberVolumes.Add(row = new(_app, member)); else row.Receiver = member; row.Refresh(); }
        var values = new Dictionary<string, object?> { [nameof(IsStopping)] = IsStopping, [nameof(NeedsDisconnect)] = NeedsDisconnect, [nameof(PlaybackCommand)] = PlaybackCommand, [nameof(HasSingleVolume)] = HasSingleVolume, [nameof(ShowVolumeControls)] = ShowVolumeControls, [nameof(Name)] = Name, [nameof(Detail)] = Detail, [nameof(Volume)] = Volume, [nameof(VolumeText)] = VolumeText, [nameof(VolumeStatus)] = VolumeStatus, [nameof(VolumeSyncing)] = VolumeSyncing,
            [nameof(VolumeWarning)] = VolumeWarning, [nameof(VolumeAlert)] = VolumeAlert, [nameof(CanSetVolume)] = CanSetVolume, [nameof(CanMute)] = CanMute, [nameof(Muted)] = Muted, [nameof(MuteLabel)] = MuteLabel, [nameof(Active)] = Active, [nameof(CanPlay)] = CanPlay, [nameof(PlayHint)] = PlayHint, [nameof(StateText)] = StateText };
        foreach (var (name, value) in values)
            if (!_display.TryGetValue(name, out var old) || !Equals(old, value))
            {
                _display[name] = value; Notify(name);
                if (name == nameof(CanPlay)) ToggleCommand.Refresh();
                if (name == nameof(CanMute)) MuteCommand.Refresh();
            }
    }
}

public sealed class TransportMemberViewModel(MemberTransportMetrics metrics) : ObservableObject
{
    public MemberTransportMetrics Metrics { get; private set; } = metrics;
    public void Update(MemberTransportMetrics value) { if (Metrics == value) return; Metrics = value; Notify(nameof(Summary)); }
    public string Host => Metrics.Host;
    private static string Count(long? value) => value?.ToString() ?? "—";
    public string Summary => string.Join("\n", new[]
    {
        L.Format("Packets sent: {0}; send errors: {1}; sync errors: {2}", Count(Metrics.PacketsSent), Count(Metrics.SendErrors), Count(Metrics.SyncErrors)),
        L.Format("Retransmission requests: {0}; packets resent: {1}", Count(Metrics.RetransmitRequests), Count(Metrics.RetransmitsSent)),
        L.Format("Not cached: {0}; expired: {1}; queue drops: {2}; resend errors: {3}", Count(Metrics.RetransmitMissing), Count(Metrics.RetransmitExpired), Count(Metrics.RetransmitQueueDrops), Count(Metrics.RetransmitSendErrors)),
        L.Format("Feedback: {0}; last successful response: {1}; failures: {2}", Metrics.FeedbackDelayed == true ? L.Get("Delayed") : Metrics.FeedbackRttMs is not null ? L.Get("Responding") : "—", Metrics.FeedbackRttMs is { } ms ? $"{ms:F1} ms" : "—", Count(Metrics.FeedbackFailures)),
        L.Format("Receiver delay parameter: {0} ({1})", Metrics.ReceiverLatencyMs is { } latency ? $"{latency:F1} ms" : "—", Metrics.ReceiverLatencyEstimated is { } estimated ? estimated ? L.Get("Requested value") : L.Get("Receiver-reported value") : "—")
    });
}
