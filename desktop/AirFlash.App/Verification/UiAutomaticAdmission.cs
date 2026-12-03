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
