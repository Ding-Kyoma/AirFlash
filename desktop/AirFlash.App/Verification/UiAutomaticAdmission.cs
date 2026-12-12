using System.Windows;
using System.Windows.Threading;
using AirFlash.App.ViewModels;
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

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
