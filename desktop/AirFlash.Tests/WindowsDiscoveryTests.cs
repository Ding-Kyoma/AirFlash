using System.ComponentModel;
using AirFlash.App.Services;
using AirFlash.Core;
using Xunit;
namespace AirFlash.Tests;

// Scoped discovery uses the same coordinator as deadline/cancellation fixtures.
// Settlement in this fake is an explicit guarantee, never an OS observation.
public sealed class WindowsDiscoveryTests
{
    private const string Type = "_airplay._tcp.local", Name = "Office._airplay._tcp.local";
    private static ServiceRecord Record(string address = "192.0.2.10") => new(Name, Type, address, 7000,
        new Dictionary<string, string> { ["deviceid"] = "synthetic-device" });
    [Fact]
    public void CompleteBrowseRetiresPendingResolveAndOnlyFreshDataRenewsTheEndpoint()
    {
        const string name = "Спальня." + Type;
        var api = new FakeDns();
        var time = new ManualTime();
        using var discovery = Create(api, time);
        var catalogs = new List<IReadOnlyList<Receiver>>();
        var failures = new List<string>();
        discovery.Changed += catalogs.Add;
        discovery.Failed += failures.Add;
        discovery.Start();
        var browse = api.Browsers[0];
        var ptr = new DnsAnnouncement(name, 120);
        var record = Record() with { Instance = name };
        var complete = new DnsAnnouncement(name, 120, record, 45);
        browse.Announce(0, ptr);
        var pending = Assert.Single(api.Resolvers);
        browse.Announce(0, complete);
        Assert.Equal(1, pending.Stops);
        pending.Resolve(0, record with { Address = "192.0.2.99" });
        time.Advance(TimeSpan.FromSeconds(25));
        discovery.Tick();
        browse.Announce(0, complete);
        Assert.Equal(record.Address, Assert.Single(Assert.Single(catalogs)).Address);
        time.Advance(TimeSpan.FromSeconds(44));
        browse.Announce(0, ptr);
        discovery.Tick();
        Assert.Single(api.Resolvers);
        Assert.Single(catalogs);
        Assert.Empty(failures);
        time.Advance(TimeSpan.FromSeconds(1));
        discovery.Tick();
        Assert.Empty(catalogs[^1]);
        Assert.Equal(2, api.Resolvers.Count);
        api.Resolvers[^1].Resolve(0, record with { Address = "192.0.2.20" });
        Assert.Equal("192.0.2.20", Assert.Single(catalogs[^1]).Address);
    }

    [Fact]
    public void UnicodeBrowseRespectsPtrExpiryGoodbyeAndInterfaceChanges()
    {
        const string name = "卧室." + Type;
        var api = new FakeDns();
        var time = new ManualTime();
        using var discovery = Create(api, time);
        IReadOnlyList<Receiver> catalog = [];
        discovery.Changed += receivers => catalog = receivers;
        discovery.Start();
        var browse = api.Browsers[0];
        var complete = new DnsAnnouncement(name, 10, Record() with { Instance = name }, 120);
        browse.Announce(0, complete);
        Assert.Single(catalog);
        time.Advance(TimeSpan.FromSeconds(10));
        discovery.Tick();
        Assert.Empty(catalog);
        browse.Announce(0, complete);
        Assert.Single(catalog);
        browse.Announce(0, complete with { Ttl = 0 });
        Assert.Empty(catalog);
        browse.Announce(0, complete);
        discovery.SetInterface("other");
        browse.Announce(0, complete);
        Assert.Empty(catalog);
        Assert.Empty(api.Resolvers);
    }

    [Fact]
    public void MissingDnsEntryPointsReportsFailureWithoutOpeningQueries()
    {
        var api = new FakeDns(); using var discovery = Create(api, dnsAvailable: () => false);
        string? failure = null; discovery.Failed += value => failure = value;
        discovery.Start(); Assert.NotNull(failure); Assert.Empty(api.Operations);
        Assert.Equal(0, discovery.Snapshot.ActiveQueries);
    }
    [Fact]
    public void CallbackErrorStatusIsReportedWithoutPublishingInvalidResults()
    {
        var api = new FakeDns(); using var discovery = Create(api);
        var failures = 0; discovery.Failed += _ => failures++;
        discovery.Start(); api.Browsers[0].Announce(5);
        api.Browsers[1].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); api.Resolvers[0].Resolve(5, null);
        Assert.Equal(2, failures); Assert.Equal(0, discovery.Snapshot.CachedRecords);
    }
    [Fact]
    public void DisposeBeforeStartDoesNotPublishRunningState()
    {
        var api = new FakeDns();
        using var discovery = Create(api);
        var running = new List<bool>();
        discovery.RunningChanged += running.Add;
        discovery.Dispose();
        Assert.Empty(running);
        Assert.Empty(api.Operations);
    }

    [Fact]
    public void UnavailableDnsReportsStoppedWithoutStartingQueries()
    {
        var api = new FakeDns();
        using var discovery = new WindowsDiscovery(api, TimeProvider.System, () => [], _ => { }, dnsAvailable: () => false);
        var running = new List<bool>();
        discovery.RunningChanged += running.Add;
        discovery.Start();
        Assert.Equal(new[] { false }, running);
        Assert.Empty(api.Operations);
    }

    [Fact]
    public void FailedBrowsersReportPausedAndHiddenInterfaceChangesNeverStartQueries()
    {
        var api = new FakeDns { FailBrowse = true }; using var discovery = Create(api);
        var running = new List<bool>(); var failures = 0;
        discovery.RunningChanged += running.Add; discovery.Failed += _ => failures++;
        discovery.Start(); Assert.Equal(new[] { false }, running); Assert.Equal(2, failures);
        discovery.Stop(); api.FailBrowse = false; discovery.SetInterface("missing"); Assert.Equal(2, api.Operations.Count);
        discovery.SetInterface(""); discovery.Start(); Assert.Equal(4, api.Browsers.Count); Assert.True(running[^1]);
    }
    [Fact]
    public void RepeatedBrowseKeepsOneResolveAndLateRetiredResultsAreRejected()
    {
        var api = new FakeDns(); using var discovery = Create(api);
        IReadOnlyList<Receiver> last = []; discovery.Changed += items => last = items;
        discovery.Start(); discovery.Start(); Assert.Equal(2, api.Browsers.Count);
        for (var i = 0; i < 100; i++) api.Browsers[0].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120));
        Assert.Single(api.Resolvers);
        api.Resolvers[0].Resolve(0, Record()); api.Resolvers[0].Resolve(0, Record("192.0.2.11"));
        Assert.Equal("192.0.2.10", Assert.Single(last).Address); Assert.Equal(1, api.Resolvers[0].Stops);
        var changes = 0; discovery.Changed += _ => changes++;
        discovery.Stop(); discovery.Stop(); Assert.Equal(0, changes);
        Assert.All(api.Operations, operation => Assert.Equal(1, operation.Stops));
        api.Resolvers[0].Resolve(0, Record("192.0.2.99")); Assert.Equal(0, changes);
        discovery.Start(); api.Browsers[2].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); api.Resolvers[1].Resolve(0, Record()); Assert.Single(last);
    }
    [Fact]
    public void RemovalCancelsOutsideCacheLockAndRejectsLateResults()
    {
        var api = new FakeDns(); using var discovery = Create(api);
        IReadOnlyList<Receiver> last = []; discovery.Changed += items => last = items;
        discovery.Start(); api.Browsers[0].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); api.Resolvers[0].Resolve(0, Record());
        api.Resolvers[0].DuringStop = () => Assert.True(Task.Run(() => api.Resolvers[0].Resolve(0, Record())).Wait(TimeSpan.FromSeconds(2)), "Cancellation held the cache lock.");
        api.Browsers[0].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 0)); Assert.Equal(1, api.Resolvers[0].Stops); Assert.Empty(last);
    }
    [Fact]
    public void EarlyCallbackCanStopBeforeStartReturns()
    {
        var api = new FakeDns { EarlyBrowse = true, EarlyResolve = true }; using var discovery = Create(api);
        discovery.Changed += items => { if (items.Count > 0) discovery.Stop(); };
        discovery.Start(); Assert.All(api.Operations, operation => Assert.Equal(1, operation.Stops)); Assert.Equal(0, discovery.Snapshot.ActiveQueries);
    }
    [Fact]
    public void FailedQueryRetriesAfterBackoffAndSwitchingInterfaceCancelsOldEpoch()
    {
        var time = new ManualTime(); var api = new FakeDns { FailResolve = true };
        using var discovery = Create(api, time, () => [new("nic", "LAN", "LAN", "192.0.2.1", true, 17)]);
        var failures = 0; discovery.Failed += _ => failures++;
        IReadOnlyList<Receiver> last = []; discovery.Changed += items => last = items;
        discovery.Start(); api.Browsers[0].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); Assert.Equal(1, failures);
        api.FailResolve = false; api.Browsers[0].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); Assert.Single(api.Resolvers);
        time.Advance(TimeSpan.FromSeconds(1)); discovery.Tick(); Assert.Equal(2, api.Resolvers.Count);
        var old = api.Operations.ToArray(); discovery.SetInterface("nic"); Assert.All(old, operation => Assert.True(operation.IsSettled));
        api.Resolvers[0].Resolve(0, Record()); Assert.Empty(last);
        Assert.All(api.Browsers.Skip(2), operation => Assert.Equal(17u, operation.Index));
        discovery.Dispose(); Assert.All(api.Operations, operation => Assert.True(operation.IsSettled));
    }
    [Fact]
    public void ChangingInterfaceRejectsDueRetriesDuringCatalogPublication()
    {
        var time = new ManualTime(); var api = new FakeDns();
        using var discovery = Create(api, time);
        discovery.Start();
        api.Browsers[0].Announce(0, new DnsAnnouncement(Name, 120));
        api.Resolvers[0].Resolve(5, null);
        api.Browsers[1].Announce(5);
        time.Advance(TimeSpan.FromSeconds(1));
        discovery.Changed += _ => discovery.Tick();
        discovery.SetInterface("missing");
        Assert.Equal(2, api.Browsers.Count);
        Assert.Single(api.Resolvers);
        Assert.Equal(0, discovery.Snapshot.ActiveQueries);
    }

    [Fact]
    public void ReentrantAdapterSelectionDoesNotRestartTheNewerSelectionTwice()
    {
        var api = new FakeDns();
        using var discovery = Create(api, adapters: () => [new("second", "LAN", "LAN", "192.0.2.2", true, 22)]);
        discovery.Start();
        discovery.Changed += _ => discovery.SetInterface("second");
        discovery.SetInterface("first");
        Assert.Equal(new uint[] { 0, 0, 22, 22 }, api.Browsers.Select(b => b.Index).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdapterWarningReachesOnlyObserversOfTheCurrentSelection(bool restore)
    {
        var api = new FakeDns();
        using var discovery = Create(api, adapters: () => [new("second", "LAN", "LAN", "192.0.2.2", true, 22)]);
        var first = new List<string>();
        var later = new List<string>();
        discovery.Failed += message =>
        {
            first.Add(message);
            if (restore) discovery.SetInterface("second");
        };
        discovery.Failed += later.Add;
        discovery.Start();
        discovery.SetInterface("missing");
        Assert.Single(first);
        if (restore)
        {
            Assert.Empty(later);
            Assert.Equal(new uint[] { 0, 0, 22, 22 }, api.Browsers.Select(b => b.Index).ToArray());
        }
        else
        {
            Assert.Equal(first, later);
            Assert.Equal(0, discovery.Snapshot.ActiveQueries);
        }
    }

    [Fact]
    public void PeriodicAdapterCheckDoesNotDelayExpiryOrResolveCancellation()
    {
        var time = new ManualTime(); var api = new FakeDns(); Action? duringProbe = null;
        using var discovery = Create(api, time, () =>
        {
            duringProbe?.Invoke();
            return [new("wifi", "Wi-Fi", "Wi-Fi", "192.0.2.2", true, 17)];
        });
        discovery.SetInterface("wifi"); discovery.Start();
        time.Advance(TimeSpan.FromSeconds(17));
        api.Browsers[0].Announce(0, new DnsAnnouncement(Name, 5));
        api.Resolvers[0].Resolve(0, Record());
        api.Browsers[0].Announce(0, new DnsAnnouncement("Waiting." + Type, 120));
        Assert.Equal(1, discovery.Snapshot.CachedRecords);
        duringProbe = () =>
        {
            duringProbe = null;
            time.Advance(TimeSpan.FromSeconds(2));
            discovery.Tick();
            Assert.Equal(1, api.Resolvers[1].Stops);
            Assert.Equal(0, discovery.Snapshot.CachedRecords);
            Assert.Equal(2, api.Resolvers.Count);
        };
        time.Advance(TimeSpan.FromSeconds(3));
        discovery.Tick();
        Assert.Null(duringProbe);
        time.Advance(TimeSpan.FromSeconds(1));
        discovery.Tick();
        Assert.Equal(3, api.Resolvers.Count);
        Assert.All(api.Resolvers, resolver => Assert.Equal(17u, resolver.Index));
    }

    [Fact]
    public void RestartRetiresPreviousQueriesBeforeReadingTheNewAdapter()
    {
        var api = new FakeDns(); Action? duringProbe = null;
        using var discovery = Create(api, adapters: () =>
        {
            duringProbe?.Invoke();
            return [new("wired", "LAN", "LAN", "192.0.2.3", true, 22)];
        });
        discovery.Start();
        api.Browsers[0].Announce(0, new DnsAnnouncement(Name, 120));
        var previous = api.Operations.ToArray();
        duringProbe = () =>
        {
            duringProbe = null;
            Assert.All(previous, operation => Assert.Equal(1, operation.Stops));
            Assert.Equal(previous.Length, api.Operations.Count);
        };
        discovery.SetInterface("wired");
        Assert.Null(duringProbe);
        Assert.Equal(new uint[] { 0, 0, 22, 22 }, api.Browsers.Select(b => b.Index).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReentrantTickWaitsForTheSelectedAdapterToBeChecked(bool staysOnline)
    {
        var time = new ManualTime(); var api = new FakeDns(); Action? duringProbe = null;
        bool online = true;
        using var discovery = Create(api, time, () =>
        {
            duringProbe?.Invoke();
            return online ? [new("wifi", "Wi-Fi", "Wi-Fi", "192.0.2.2", true, 17)] : [];
        });
        discovery.SetInterface("wifi"); discovery.Start();
        api.Browsers[0].Announce(0, new DnsAnnouncement(Name, 120));
        api.Resolvers[0].Resolve(5, null);
        int? countDuringProbe = null;
        duringProbe = () =>
        {
            duringProbe = null;
            discovery.Tick();
            countDuringProbe = api.Resolvers.Count;
        };
        online = staysOnline;
        time.Advance(TimeSpan.FromSeconds(20));
        discovery.Tick();
        Assert.Equal(1, countDuringProbe);
        Assert.Equal(staysOnline ? 2 : 1, api.Resolvers.Count);
        Assert.All(api.Operations, operation => Assert.Equal(17u, operation.Index));
    }

    [Fact]
    public void TtlExpiresOnlyWhileScanningAndResumedCacheGetsGracePeriod()
    {
        var time = new ManualTime(); var api = new FakeDns(); using var discovery = Create(api, time);
        IReadOnlyList<Receiver> last = []; discovery.Changed += items => last = items;
        discovery.Start(); api.Browsers[0].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); api.Resolvers[0].Resolve(0, Record());
        discovery.Stop(); time.Advance(TimeSpan.FromMinutes(5)); discovery.Tick(); Assert.Single(last);
        discovery.Start(); time.Advance(TimeSpan.FromSeconds(9)); discovery.Tick(); Assert.Single(last);
        time.Advance(TimeSpan.FromSeconds(1)); discovery.Tick(); Assert.Empty(last);
        api.Browsers[2].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 30)); api.Resolvers[1].Resolve(0, Record());
        time.Advance(TimeSpan.FromSeconds(30)); discovery.Tick(); Assert.Empty(last); Assert.Equal(1, api.Resolvers[1].Stops);
    }
    [Fact]
    public void RepeatedFakeSessionsSettleWithTheExplicitFakeBoundaryGuarantee()
    {
        var api = new FakeDns(); using var discovery = Create(api);
        for (var i = 0; i < 100; i++)
        {
            discovery.Start(); api.Browsers[^2].Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); api.Resolvers[^1].Resolve(0, Record()); discovery.Stop();
            Assert.All(api.Operations, operation => Assert.Equal(1, operation.Stops)); Assert.Equal(0, discovery.Snapshot.NativeOwners);
        }
    }
    private static WindowsDiscovery Create(FakeDns api, ManualTime? time = null, Func<IReadOnlyList<DiscoveryAdapter>>? adapters = null, Func<bool>? dnsAvailable = null)
        => new(api, time ?? new(), adapters ?? (() => []), _ => { }, dnsAvailable: dnsAvailable);
    private sealed class FakeDns : IDnsServiceApi
    {
        public List<Operation> Operations { get; } = [];
        public List<Operation> Browsers => Operations.Where(operation => !operation.IsResolve).ToList();
        public List<Operation> Resolvers => Operations.Where(operation => operation.IsResolve).ToList();
        public bool EarlyBrowse, EarlyResolve, FailResolve, FailBrowse;
        public IDnsServiceOperation CreateBrowse(string type, uint index, Action<uint, IReadOnlyList<DnsAnnouncement>> callback) => Create(type, index, callback, null);
        public IDnsServiceOperation CreateResolve(string instance, string type, uint index, Action<uint, ServiceRecord?> callback) => Create(instance, index, null, callback);
        private Operation Create(string name, uint index, Action<uint, IReadOnlyList<DnsAnnouncement>>? browse, Action<uint, ServiceRecord?>? resolve)
        {
            var operation = new Operation(this, Operations.Count + 1, name, index, browse, resolve); Operations.Add(operation); return operation;
        }
    }
    private sealed class Operation(FakeDns owner, long token, string name, uint index, Action<uint, IReadOnlyList<DnsAnnouncement>>? browse, Action<uint, ServiceRecord?>? resolve) : IDnsServiceOperation
    {
        public long Token => token;
        public string Name => name;
        public uint Index => index;
        public bool IsResolve => resolve is not null;
        public bool IsSettled { get; private set; }
        public int Stops { get; private set; }
        public Action? DuringStop;
        public event Action? Settled;
        public event Action<string>? CancellationFailed { add { } remove { } }
        public event Action<string>? CallbackFailed { add { } remove { } }
        public uint Start()
        {
            if (IsResolve ? owner.FailResolve : owner.FailBrowse) { Settle(); throw new Win32Exception(87); }
            if (IsResolve && owner.EarlyResolve) Resolve(0, Record());
            if (!IsResolve && owner.EarlyBrowse) Announce(0, new DnsAnnouncement(WindowsDiscoveryTests.Name, 120)); return 9506;
        }
        public uint Cancel() { if (IsSettled) return 0; Stops++; DuringStop?.Invoke(); Settle(); return 0; }
        public void Announce(uint status, params DnsAnnouncement[] values) => browse!(status, values);
        public void Resolve(uint status, ServiceRecord? value) => resolve!(status, value);
        private void Settle() { if (IsSettled) return; IsSettled = true; Settled?.Invoke(); }
    }
    private sealed class ManualTime : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan span) => _timestamp += span.Ticks;
    }
}
