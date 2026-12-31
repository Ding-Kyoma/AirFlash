using System.Windows;
using System.Windows.Threading;
using AirFlash.App.ViewModels;
using AirFlash.App.Services;
using AirFlash.Core;
using static AirFlash.App.Verification.UiSmoke;

namespace AirFlash.App.Verification;

internal static class UiAutomaticAdmission
{
    public static async Task RunAsync(List<string> checks)
    {
        foreach (var change in new[] { "pair", "stop", "absent", "disabled", "duplicate" })
            await VerifyAsync(change, checks);
        await VerifyStopAndApplyAsync(stopDuringSave: false, checks);
        await VerifyStopAndApplyAsync(stopDuringSave: true, checks);
        await VerifyQuitAsync(switching: false, checks);
        await VerifyQuitAsync(switching: false, checks, queued: true);
        await VerifyQuitAsync(switching: true, checks);
        await VerifyLocalControlAsync(checks);
    }

    private static async Task VerifyQuitAsync(bool switching, List<string> checks, bool queued = false)
    {
        var dispatcher = Application.Current.Dispatcher;
        var limit = TimeSpan.FromSeconds(6);
        var store = new MemoryStore();
        var current = new Receiver("current", "Current", "192.0.2.1");
        var replacement = new Receiver("next", "Next", "192.0.2.2");
        var discovery = new MockDiscovery { Items = [current, replacement] };
        var engine = new MockFactory();
        await using var app = new AppViewModel(store, discovery, new MockAutostart(), new MockAudio(), engine, dispatcher);
        var catalog = Signal();
        app.CatalogChanged += () => catalog.TrySetResult();
        discovery.Publish();
        await catalog.Task.WaitAsync(limit);
        var started = Signal();
        app.Session.Changed += state => { if (state.State == PlaybackState.Streaming) started.TrySetResult(); };
        await app.ToggleAsync(current);
        await started.Task.WaitAsync(limit);
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        if (switching)
        {
            var stopping = engine.StopEntered = Signal();
            var cleanup = engine.StopGate = Signal();
            var change = app.ToggleAsync(replacement);
            try
            {
                await stopping.Task.WaitAsync(limit);
                app.BeginShutdown();
            }
            finally { cleanup.TrySetResult(); }
            await change.WaitAsync(limit);
            await app.DisposeAsync().AsTask().WaitAsync(limit);
            if (engine.CreatedCount != 1 || store.Saved.LastReceiverId != current.Id)
                throw new InvalidOperationException("Quit persisted or started the rejected replacement.");
            checks.Add("Quit during receiver cleanup preserves the last admitted receiver");
            return;
        }
        var owner = app.Session.CaptureAutomaticRequest().Generation;
        using var editor = new SettingsViewModel(app);
        editor.Draft.LatencyMode = "custom";
        editor.Draft.CustomBufferMs = 150;
        editor.Draft.AutoConnectOnDiscover = true;
        var entered = store.SaveEntered = Signal();
        var release = store.SaveGate = Signal();
        var volumeSave = Task.CompletedTask;
        Task<bool> apply;
        try
        {
            if (queued)
            {
                app.MasterVolume = 37;
                volumeSave = app.FlushVolumeAsync();
                await entered.Task.WaitAsync(limit);
            }
            apply = editor.ApplyAsync();
            if (!queued) await entered.Task.WaitAsync(limit);
            app.BeginShutdown();
            if (editor.ApplicationCompleted.IsCompleted || !app.IsClosing)
                throw new InvalidOperationException("Quit must close admission before waiting for Apply.");
        }
        finally { release.TrySetResult(); }
        await volumeSave.WaitAsync(limit);
        if (!await apply.WaitAsync(limit) || store.Saved.LatencyMode != "custom" || app.Settings.CustomBufferMs != 150)
            throw new InvalidOperationException(queued ? "Quit lost Apply queued behind a volume save." : "Quit lost a settings save already in progress.");
        if (queued && (store.Saved.MasterVolume != 37 || store.Saved.CustomBufferMs != 150))
            throw new InvalidOperationException("Quit must preserve both the volume and the queued settings edit.");
        var row = app.Receivers.Single(r => r.Receiver.Id == current.Id);
        if (app.Session.CaptureAutomaticRequest().Generation != owner || app.Snapshot.State != PlaybackState.Streaming
            || row.PlaybackCommand != app.StopCommand || !row.PlaybackCommand.CanExecute(null))
            throw new InvalidOperationException("Apply replaced the active connection or hid Stop during Quit.");
        await app.StopAsync().WaitAsync(limit);
        await app.TryAutoConnectAsync();
        await app.ToggleAsync(current);
        if (app.Snapshot.State != PlaybackState.Idle || row.PlaybackCommand.CanExecute(null) || engine.CreatedCount != 1)
            throw new InvalidOperationException("Playback was readmitted during Quit.");
        checks.Add(queued ? "Quit preserves Apply queued behind a volume save without restarting playback"
            : "Quit preserves the pending save and Stop without admitting replacement playback");
    }

    private static async Task VerifyStopAndApplyAsync(bool stopDuringSave, List<string> checks)
    {
        var dispatcher = Application.Current.Dispatcher;
        var store = new MemoryStore();
        var candidate = new Receiver("candidate", "Candidate", "192.0.2.1");
        var discovery = new MockDiscovery { Items = [candidate] };
        var engine = new MockFactory();
        await using var app = new AppViewModel(store, discovery, new MockAutostart(), new MockAudio(), engine, dispatcher);
        var catalog = Signal();
        app.CatalogChanged += () => catalog.TrySetResult();
        discovery.Publish();
        await catalog.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var started = Signal();
        app.Session.Changed += state => { if (state.State == PlaybackState.Streaming) started.TrySetResult(); };
        await app.ToggleAsync(candidate);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        if (!app.StopCommand.CanExecute(null) || store.Saved.AutoConnectOnDiscover)
            throw new InvalidOperationException("Expected active manual playback with auto-connect disabled.");
        var baseline = app.Settings.Clone();
        var draft = baseline.Clone();
        draft.AutoConnectOnDiscover = true;
        if (!stopDuringSave) await app.StopAsync();
        var entered = store.SaveEntered = Signal();
        var release = store.SaveGate = Signal();
        var apply = app.ApplyAsync(baseline, draft);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (stopDuringSave) await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (app.Session.Snapshot.State != PlaybackState.Idle) throw new InvalidOperationException("Stop did not finish.");
        }
        finally { release.TrySetResult(); }
        await apply.WaitAsync(TimeSpan.FromSeconds(8));
        if (!store.Saved.AutoConnectOnDiscover) throw new InvalidOperationException("Apply was not persisted.");
        var resumed = Signal();
        app.Session.Changed += state => { if (state.State == PlaybackState.Streaming) resumed.TrySetResult(); };
        await app.TryAutoConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        if (app.Session.Snapshot.IsActive && app.Session.Snapshot.State != PlaybackState.Streaming)
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var starts = engine.Commands.Count(command => command.Text("command") == "start");
        var stateAfter = app.Session.Snapshot.State;
        var order = stopDuringSave ? "during-save" : "before-apply";
        if (starts != (stopDuringSave ? 1 : 2) ||
            stateAfter != (stopDuringSave ? PlaybackState.Idle : PlaybackState.Streaming))
            throw new InvalidOperationException($"Stop {order}: saved auto-connect={store.Saved.AutoConnectOnDiscover}, engine starts={starts}, state={stateAfter}.");
        checks.Add($"Stop {order} preserved the newer intent; engine starts={starts}.");
    }

    private static async Task VerifyAsync(string change, List<string> checks)
    {
        var dispatcher = Application.Current.Dispatcher;
        var store = new MemoryStore();
        var settings = store.Load();
        settings.AutoConnectOnDiscover = true;
        settings.LastReceiverId = "previous";
        store.Save(settings);
        var discovery = new MockDiscovery { Items = [new("candidate", "Candidate", "192.0.2.1")] };
        var engine = new MockFactory();
        await using var app = new AppViewModel(store, discovery, new MockAutostart(), new MockAudio(), engine, dispatcher);
        var catalog = Signal();
        app.CatalogChanged += () => catalog.TrySetResult();
        discovery.Publish();
        await catalog.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

        var entered = store.SaveEntered = Signal();
        var release = store.SaveGate = Signal();
        app.MasterVolume = 37;
        var automatic = app.TryAutoConnectAsync();
        Task subsequent = Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (change)
            {
                case "pair":
                    await app.Session.PairAsync(new("manual", "Manual", "192.0.2.2"), app.Settings.Clone(),
                        (_, _) => Task.FromResult<string?>(null));
                    break;
                case "stop": await app.StopAsync(); break;
                case "absent":
                    discovery.Items = [];
                    discovery.Publish();
                    break;
                case "disabled":
                    var draft = app.Settings.Clone();
                    draft.AutoConnectOnDiscover = false;
                    subsequent = app.ApplyAsync(app.Settings, draft);
                    break;
                case "duplicate": subsequent = app.TryAutoConnectAsync(); break;
            }
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(automatic, subsequent).WaitAsync(TimeSpan.FromSeconds(8));
        if (change == "stop") await app.TryAutoConnectAsync();
        var snapshot = app.Session.Snapshot;
        bool correct = change switch
        {
            "pair" => snapshot.State == PlaybackState.Pairing && snapshot.Receiver?.Id == "manual",
            "duplicate" => snapshot.IsActive && snapshot.Receiver?.Id == "candidate",
            _ => snapshot.State == PlaybackState.Idle
        };
        if (!correct || store.Saved.MasterVolume != 37 ||
            store.Saved.LastReceiverId != (change == "duplicate" ? "candidate" : "previous") ||
            change != "duplicate" && engine.Commands.Any(c => c.Text("command") == "start"))
            throw new InvalidOperationException($"Automatic admission after {change}: {snapshot.State}, saved receiver {store.Saved.LastReceiverId}.");
        checks.Add($"Delayed automatic admission after {change} preserves the requested session and saved settings");
    }

    private static async Task VerifyLocalControlAsync(List<string> checks)
    {
        var dispatcher = Application.Current.Dispatcher;
        var store = new MemoryStore();
        var settings = store.Load();
        settings.AutoConnectOnDiscover = true;
        settings.LastReceiverId = "last";
        store.Save(settings);
        var receiver = new Receiver("last", "Last", "192.0.2.1");
        var discovery = new MockDiscovery { Items = [receiver] };
        var engine = new MockFactory();
        await using var app = new AppViewModel(store, discovery, new MockAutostart(), new MockAudio(), engine, dispatcher);
        var limit = TimeSpan.FromSeconds(8);
        // Inhibit background discovery-triggered connect until the explicit CLI request.
        await app.StopAsync();
        var catalog = Signal();
        app.CatalogChanged += () => catalog.TrySetResult();
        discovery.Publish();
        await catalog.Task.WaitAsync(limit);
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var pipeName = "AirFlash.Test.LocalControl." + Guid.NewGuid().ToString("N");
        await using var control = new LocalControl(pipeName, (command, cancellation) =>
            dispatcher.InvokeAsync(() => app.ControlAsync(command),
                DispatcherPriority.Normal, cancellation).Task.Unwrap(), _ => { });
        Task<LocalControlReply> Send(LocalControlCommand command) => LocalControl.SendAsync(pipeName, command).WaitAsync(limit);
        if ((await Send(LocalControlCommand.Status)).Active != false || engine.CreatedCount != 0)
            throw new InvalidOperationException("Reading status must not start playback.");
        if ((await Send(LocalControlCommand.Connect)).Result != "accepted")
            throw new InvalidOperationException("Explicit connect did not admit the saved auto-connect receiver.");
        var active = await Send(LocalControlCommand.Status);
        if (active.Active != true || active.ReceiverId != receiver.Id || engine.CreatedCount != 1)
            throw new InvalidOperationException("Control status did not reflect the admitted session.");
        if ((await Send(LocalControlCommand.Connect)).Result != "already_active" || engine.CreatedCount != 1)
            throw new InvalidOperationException("Repeated connect must not toggle or restart playback.");
        if (!(await Send(LocalControlCommand.Disconnect)).Ok || (await Send(LocalControlCommand.Status)).Active != false)
            throw new InvalidOperationException("Control disconnect did not use the normal stop path.");
        await app.TryAutoConnectAsync();
        if (app.Session.Snapshot.IsActive)
            throw new InvalidOperationException("Control disconnect failed to suppress automatic restart.");
        settings = app.Settings;
        settings.AutoConnectOnDiscover = false;
        if ((await Send(LocalControlCommand.Connect)).Result != "auto_connect_disabled" || engine.CreatedCount != 1)
            throw new InvalidOperationException("Local control must respect the user's auto-connect permission.");
        checks.Add("Local control status is read-only; connect is non-toggling and respects auto-connect; disconnect suppresses automatic restart");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
