using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AirFlash.App.ViewModels;
using AirFlash.Core;
using Xunit;
namespace AirFlash.Tests;

public sealed class SessionTests
{
    [Fact]
    public async Task StopCancelsTheSessionBeforeWaitingForABlockedLiveCommand()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.BeforeSend = async (command, cancellation) =>
        {
            if (command.Command != "set_gain") return;
            entered.TrySetResult();
            await Task.WhenAny(process.DisposedSignal.Task, release.Task).WaitAsync(cancellation);
            throw new ObjectDisposedException("engine");
        };
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        try
        {
            await controller.StartAsync(Pod(), Settings());
            await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
            var mute = controller.SetMutedAsync(true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await mute.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
            Assert.True(process.Disposed);
            Assert.Equal(1, factory.OpenCount);
        }
        finally { release.TrySetResult(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdaptiveStereoStartsBothMembersAtFiftyAndReconnectsAtTheSameInitialTarget(bool software)
    {
        var (group, settings) = SoftwareGroup();
        if (!software) group = group with { Id = "stereo:pair", StereoId = "pair", IsSoftwareGroup = false };
        settings.LatencyMode = "adaptive";
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        await controller.StartAsync(group, settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        foreach (var process in new[] { first, second })
        {
            if (process == second)
            {
                first.EmitData(new { @event = "error", code = "timeline_expired", retryable = true });
                await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            var start = Assert.Single(process.Commands, c => c.Command == "start").Parameters;
            Assert.Equal(50, start.Integer("latency_ms"));
            Assert.All(start.GetProperty("peers").EnumerateArray(), peer => Assert.Equal(50, peer.GetProperty("profile").Integer("latency_ms")));
        }
    }
    [Fact]
    public async Task TimelineExpiredRecoverySurvivesTransientConnectFailureAndReconnects()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        second.BeforeSend = (cmd, ct) =>
        {
            if (cmd.CommandName == "start") throw new IOException("connect 192.168.0.x:7000");
            return Task.CompletedTask;
        };
        var third = new FakeConnection();
        var factory = new FakeFactory(first, second, third);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings();
        settings.ForceReconnect = false;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        first.EmitData(new { @event = "error", code = "timeline_expired", retryable = true });

        await third.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(3, factory.OpenCount);
    }
    [Theory]
    [InlineData("engine_error")]
    [InlineData("socket_error")]
    public async Task TimelineExpiredRecoverySurvivesRetryableEngineFaultAndReconnects(string code)
    {
        var first = new FakeConnection();
        var second = new FakeConnection(autoReady: false);
        second.BeforeSend = (cmd, _) =>
        {
            if (cmd.CommandName == "start")
                second.EmitData(new { @event = "error", code, retryable = true, message = "connect 192.168.0.x:7000" });
            return Task.CompletedTask;
        };
        var third = new FakeConnection();
        var factory = new FakeFactory(first, second, third);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings();
        settings.ForceReconnect = false;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        first.EmitData(new { @event = "error", code = "timeline_expired", retryable = true });

        await third.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(3, factory.OpenCount);
        Assert.Equal(2, controller.Snapshot.Diagnostics?.ReconnectCount ?? -1);
    }
    [Theory]
    [InlineData("custom", true, true)]
    [InlineData("custom", false, false)]
    [InlineData("adaptive", true, false)]
    public async Task ForcedLatencyIsAnOptionalStartParameterAndAdaptiveIgnoresIt(string mode, bool force, bool expected)
    {
        var process = new FakeConnection { SupportsForcedLatency = expected };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = mode; settings.ForceLatency = force; settings.CustomBufferMs = 375;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var start = Assert.Single(process.Commands, c => c.Command == "start").Parameters;
        Assert.Equal(expected, start.TryGetProperty("force_latency", out _));
        if (expected) { Assert.True(start.GetProperty("force_latency").GetBoolean()); Assert.Equal(375, start.Integer("latency_ms")); }
    }
    [Fact]
    public async Task ForcedLatencyRefusesAnOldEngineWithoutStartingOrRetrying()
    {
        var process = new FakeConnection { SupportsForcedLatency = false };
        var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceLatency = true; settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal("forced_latency_unsupported", controller.Snapshot.Diagnostics?.LastFault?.Code);
        Assert.DoesNotContain(process.Commands, c => c.Command == "start");
        Assert.Equal(1, factory.OpenCount);
    }
    [Fact]
    public async Task ForcedReconnectKeepsTheTargetAndTurningForceOffRebuildsTheSession()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var third = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second, third), new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.LatencyMode = "custom"; settings.CustomBufferMs = 375; settings.ForceLatency = true;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "error", code = "timeline_expired", retryable = true, message = "late" });
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var start = Assert.Single(second.Commands, c => c.Command == "start").Parameters;
        Assert.Equal(375, start.Integer("latency_ms")); Assert.True(start.GetProperty("force_latency").GetBoolean());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.ForceLatency = false;
        await controller.UpdateSettingsAsync(settings);
        await third.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(Assert.Single(third.Commands, c => c.Command == "start").Parameters.TryGetProperty("force_latency", out _));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConflictingForcedGroupSettingsAreRejectedBeforeOpeningAnEngine(bool differentTarget)
    {
        var (receiver, settings) = SoftwareGroup();
        settings.ForceLatency = true;
        if (differentTarget) { settings.Options("a").LatencyMode = "custom"; settings.Options("a").CustomBufferMs = 400; }
        else settings.Options("a").ForceLatency = false;
        var factory = new FakeFactory();
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync(receiver, settings));
        Assert.Equal(0, factory.OpenCount); Assert.Single(settings.SoftwareGroups);
    }
    [Fact]
    public async Task ForcedGroupPreservesOffsetsAndAChangedMemberPolicyCannotKeepTheOldSession()
    {
        var (receiver, settings) = SoftwareGroup();
        settings.LatencyMode = "custom"; settings.CustomBufferMs = 375; settings.ForceLatency = true;
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var start = Assert.Single(process.Commands, c => c.Command == "start").Parameters;
        Assert.True(start.GetProperty("force_latency").GetBoolean());
        var peers = start.GetProperty("peers").EnumerateArray().ToArray();
        Assert.All(peers, p => Assert.Equal(375, p.GetProperty("profile").Integer("latency_ms")));
        Assert.Equal(-80, peers.Single(p => p.Text("receiver_id") == "a").GetProperty("profile").Integer("sync_offset_ms"));
        Assert.Equal(25, peers.Single(p => p.Text("receiver_id") == "b").GetProperty("profile").Integer("sync_offset_ms"));
        settings.Options("a").ForceLatency = false;
        await controller.UpdateSettingsAsync(settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal("forced_latency_conflict", controller.Snapshot.Diagnostics?.LastFault?.Code);
        Assert.False(controller.Snapshot.Diagnostics?.LastFault?.Retryable);
        Assert.True(process.Disposed);
        Assert.Equal(1, factory.OpenCount);
        Assert.Single(settings.SoftwareGroups);
    }
    [Theory]
    [InlineData("realtime", true)]
    [InlineData("buffered", false)]
    public async Task AdaptiveLatencyUsesTheNegotiatedProfileAndResetsAfterStandby(string transport, bool shouldRaise)
    {
        var process = new FakeConnection { ReceiverCapabilityResponse = new { @event = "receiver_capabilities",
            members = new[] { new { receiver_id = "a", host = "127.0.0.1", port = 7000, known = true,
                profiles = new[] { new { codec = "auto", transport = "auto", timing = "auto", sample_rate = 44100,
                    selected_codec = transport == "buffered" ? "alac" : "pcm", selected_transport = transport, selected_timing = "ptp" } } } } } };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(10) });
        var settings = Settings(); settings.LatencyMode = "adaptive";
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var initial = transport == "buffered" ? 50 : 60;
        Assert.Equal(initial, process.Commands.Single(c => c.Command == "start").Parameters.Integer("latency_ms"));
        process.EmitData(new { @event = "negotiated", receiver_id = "a", codec = transport == "buffered" ? "alac" : "pcm", transport, timing = "ptp" });
        for (var i = 0; i < 3; i++) process.EmitData(new { @event = "warning", code = "timeline_reanchored", recovered = true });
        process.EmitData(new { @event = "capture_metrics", metrics = new { underrun_packets = 42 } });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 42);
        if (shouldRaise)
        {
            Assert.Equal(20, Assert.Single(process.Commands, c => c.Command == "set_lead").Parameters.Integer("ms"));
            process.ConfirmLead(20);
            await Until(() => controller.Snapshot.TargetLatency == 80);
        }
        else Assert.DoesNotContain(process.Commands, c => c.Command == "set_lead");
        process.Emit("standby"); process.Emit("resuming"); process.Emit("streaming");
        process.EmitData(new { @event = "capture_metrics", metrics = new { underrun_packets = 43 } });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 43);
        Assert.Equal(initial, controller.Snapshot.TargetLatency);
    }
    [Theory]
    [InlineData("normal", "adaptive", true, true)]
    [InlineData("adaptive", "custom", true, false)]
    [InlineData("adaptive", null, false, false)]
    public async Task AdaptiveLeadUsesDeviceOverrideAndFreshIntervalMetrics(string global, string? device, bool interval, bool shouldRaise)
    {
        var process = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(10) });
        var settings = Settings(); settings.LatencyMode = global;
        settings.Options("a").LatencyMode = device;
        settings.Options("a").CustomBufferMs = 400;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "negotiated", receiver_id = "a", codec = "alac", transport = "realtime", timing = "ptp" });
        for (var i = 0; i < 10; i++)
            process.EmitData(new { @event = "transport_metrics", lateness = new { p99_ms = 8.0 },
                lateness_interval = interval ? new { p99_ms = 8.0 } : null, session_uptime_ms = i * 1000 });
        await Until(() => controller.Snapshot.Diagnostics?.Transport?.SessionUptimeMs == 9000);
        if (shouldRaise)
        {
            await Until(() => process.Commands.Any(c => c.Command == "set_lead"));
            Assert.Equal(10, process.Commands.Single(c => c.Command == "set_lead").Parameters.Integer("ms"));
            Assert.Equal(50, controller.Snapshot.TargetLatency);
            process.ConfirmLead(10);
            await Until(() => controller.Snapshot.TargetLatency == 60);
            for (var i = 0; i < 20; i++)
                process.EmitData(new { @event = "warning", code = "timeline_reanchored", recovered = true });
            process.EmitData(new { @event = "capture_metrics", metrics = new { underrun_packets = 42 } });
            await Until(() => controller.Snapshot.Metrics?.Underruns == 42);
            Assert.Single(process.Commands, c => c.Command == "set_lead");
        }
        else Assert.DoesNotContain(process.Commands, c => c.Command == "set_lead");
    }
    [Fact]
    public async Task AdaptiveLeadDoesNotCarryAcrossPlaybackRuns()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(10) });
        var settings = Settings(); settings.LatencyMode = "adaptive";
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "negotiated", receiver_id = "a", codec = "alac", transport = "realtime", timing = "ptp" });
        for (var i = 0; i < 3; i++) first.EmitData(new { @event = "warning", code = "timeline_reanchored", recovered = true });
        await Until(() => first.Commands.Any(c => c.Command == "set_lead"));
        first.ConfirmLead(10);
        await Until(() => controller.Snapshot.TargetLatency == 60);
        await controller.StopAsync();
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(50, controller.Snapshot.TargetLatency);
        Assert.DoesNotContain(second.Commands, c => c.Command == "set_lead");
    }
    [Fact]
    public async Task DiagnosticsUseThePlayingEngineWithoutCompetingForItsReader()
    {
        var process = new FakeConnection();
        var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(10) }, sessionRecords: _ => { });
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var export = DiagnosticExport.SnapshotAsync(controller);
        await Until(() => process.Commands.Any(c => c.Command == "diag_summary"));
        process.EmitData(new { @event = "capture_metrics", metrics = new { underrun_packets = 7 } });
        process.EmitData(new { @event = "diag_summary", id = process.DiagnosticIds.Single(), session = new { session_epoch = 1, packets = 1234 } });
        var result = await export.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1234, result!.Value.GetProperty("session").Integer("packets"));
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal(7, controller.Snapshot.Metrics!.Underruns);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
    }
    [Fact]
    public async Task DiagnosticRepliesAfterCancellationCannotCompleteANewerRequestOrPopulateItsCache()
    {
        var process = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(),
            timing: Fast with { Read = TimeSpan.FromSeconds(10) }, sessionRecords: _ => { });
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        using var cancelled = new CancellationTokenSource();
        var first = controller.DiagnosticSnapshotAsync(cancelled.Token);
        await Until(() => process.DiagnosticIds.Count == 1);
        cancelled.Cancel();
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(2)));
        var second = controller.DiagnosticSnapshotAsync();
        await Until(() => process.DiagnosticIds.Count == 2);
        var ids = process.DiagnosticIds.ToArray();
        process.EmitData(new { @event = "diag_summary", id = ids[0], session = new { session_epoch = 1, marker = "late" } });
        process.EmitData(new { @event = "diag_summary", session = new { session_epoch = 1, marker = "unsolicited" } });
        process.Emit("capture_metrics", metrics: new { underrun_packets = 7 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 7);
        Assert.False(second.IsCompleted);
        process.EmitData(new { @event = "diag_summary", id = ids[1], session = new { session_epoch = 1, marker = "accepted" } });
        var result = await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("accepted", result!.Value.GetProperty("session").Text("marker"));
        await controller.StopAsync();
        Assert.Equal(result.Value.GetRawText(), (await controller.DiagnosticSnapshotAsync())!.Value.GetRawText());
    }

    [Theory]
    [InlineData("reply")]
    [InlineData("write-failure")]
    [InlineData("replacement")]
    public async Task ExportUsesReceiptHistoryForAnAcceptedReplyAndRequestHistoryOtherwise(string outcome)
    {
        var process = new FakeConnection();
        var replacement = new FakeConnection(autoReady: false);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.BeforeSend = async (command, cancellation) =>
        {
            if (command.Command != "diag_summary") return;
            sent.TrySetResult();
            await release.Task.WaitAsync(cancellation);
            if (outcome == "write-failure") throw new IOException("Synthetic export failure");
        };
        await using var controller = new SessionController(new FakeFactory(process, replacement), new FakeAudio(),
            timing: Fast with { Read = TimeSpan.FromSeconds(10) }, sessionRecords: _ => { });
        try
        {
            await controller.StartAsync(Pod(), Settings());
            await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
            void Emit(ulong value) => process.Emit("capture_metrics", metrics: new { padded_frames = value });
            Emit(0); Emit(1);
            await Until(() => controller.Snapshot.Diagnostics?.CounterDeltaHistory?.Count == 1);

            var request = DiagnosticExport.ComposeAsync("test", "test", controller);
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Emit(3);
            process.EmitData(new { @event = "diag_summary", id = process.DiagnosticIds.Single(), session = new { session_epoch = 1, marker = 1 } });
            Emit(7);
            await Until(() => controller.Snapshot.Diagnostics?.CounterDeltaHistory?.Count == 3);
            if (outcome == "replacement")
            {
                await controller.StartAsync(Pod("next"), Settings());
                await replacement.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                // Started signals the command write. Counter baselines only
                // begin once the reader has accepted the streaming event.
                replacement.Emit("streaming");
                await Until(() => controller.Snapshot is { State: PlaybackState.Streaming, Receiver.Id: "next" });
                replacement.Emit("capture_metrics", metrics: new { padded_frames = 0 });
                replacement.Emit("capture_metrics", metrics: new { padded_frames = 99 });
                await Until(() => controller.Snapshot.Diagnostics?.CounterDeltaHistory?.Count == 1);
                var delta = Assert.Single(controller.Snapshot.Diagnostics!.CounterDeltaHistory!);
                Assert.Equal(99UL, delta.Counters!["padded_frames"]);
            }
            release.TrySetResult();
            var text = await request.WaitAsync(TimeSpan.FromSeconds(2));
            using var bundle = JsonDocument.Parse(text);
            Assert.Equal(outcome == "reply", bundle.RootElement.TryGetProperty("session", out _));
            var history = bundle.RootElement.GetProperty("counter_delta_history");
            Assert.Equal(outcome == "reply" ? new ulong[] { 1, 2 } : [1],
                history.EnumerateArray().Select(item => item.GetProperty("counters").GetProperty("padded_frames").GetUInt64()));
            Assert.DoesNotContain("127.0.0.1", text);
            await controller.StopAsync();
            using var cached = JsonDocument.Parse(await DiagnosticExport.ComposeAsync("test", "test", controller));
            Assert.Equal(outcome == "reply", cached.RootElement.TryGetProperty("session", out _));
            if (outcome == "reply") Assert.Equal(history.GetRawText(), cached.RootElement.GetProperty("counter_delta_history").GetRawText());
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ReconnectingToAnEngineWithTheSameEpochCannotReuseTheOldSummary()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var settings = Settings();
        settings.ForceReconnect = true;
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(),
            timing: Fast with { Read = TimeSpan.FromSeconds(10) }, sessionRecords: _ => { });
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var previous = controller.DiagnosticSnapshotAsync();
        await Until(() => first.DiagnosticIds.Count == 1);
        first.EmitData(new { @event = "diag_summary", id = first.DiagnosticIds.Single(), session = new { session_epoch = 1, marker = "first" } });
        Assert.Equal("first", (await previous)!.Value.GetProperty("session").Text("marker"));

        first.EmitData(new { @event = "error", code = "timeline_expired", retryable = true });
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var current = controller.DiagnosticSnapshotAsync();
        await Until(() => second.DiagnosticIds.Count == 1);
        second.EmitData(new { @event = "diag_summary", id = first.DiagnosticIds.Single(), session = new { session_epoch = 1, marker = "stale" } });
        second.Emit("capture_metrics", metrics: new { underrun_packets = 5 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 5);
        Assert.False(current.IsCompleted);
        await controller.StopAsync();
        Assert.Null(await current.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Null(await controller.DiagnosticSnapshotAsync());
    }

    [Fact]
    public async Task EngineWithoutDiagnosticCapabilityReceivesNoSummaryCommand()
    {
        var process = new FakeConnection { SupportsDiagnostics = false };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(),
            timing: Fast, sessionRecords: _ => { });
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Null(await controller.DiagnosticSnapshotAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Empty(process.DiagnosticIds);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("missing", false)]
    [InlineData("null", false)]
    [InlineData("text", false)]
    [InlineData("zero", false)]
    [InlineData("older", false)]
    [InlineData("newer", false)]
    public async Task DiagnosticRepliesMustMatchTheObservedTransportEpoch(string? invalidEpoch, bool legacy)
    {
        var process = new FakeConnection { SupportsAdaptiveLead = false };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(),
            timing: Fast with { Read = TimeSpan.FromSeconds(10) }, sessionRecords: _ => { });
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        if (!legacy)
        {
            process.EmitData(new { @event = "transport_metrics", session_epoch = 2 });
            await Until(() => controller.Snapshot.Diagnostics?.Transport?.SessionEpoch == 2);
        }
        var export = controller.DiagnosticSnapshotAsync();
        await Until(() => process.DiagnosticIds.Count == 1);
        object summary = invalidEpoch switch
        {
            "null" => new { session_epoch = (int?)null },
            "text" => new { session_epoch = "2" },
            "zero" => new { session_epoch = 0 },
            "older" => new { session_epoch = 1 },
            "newer" => new { session_epoch = 3 },
            _ => new { packets = 1 }
        };
        process.EmitData(new { @event = "diag_summary", id = process.DiagnosticIds.Single(), session = summary });
        var reply = await export.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(legacy, reply.HasValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticReplyBeforeSendFinishesIsNeverCachedAfterFailureOrStandby(bool sendFails)
    {
        var process = new FakeConnection();
        var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.BeforeSend = async (cmd, cancellation) =>
        {
            if (cmd.Command != "diag_summary") return;
            process.EmitData(new { @event = "diag_summary", id = process.DiagnosticIds.Single(), session = new { session_epoch = 1 } });
            process.Emit("capture_metrics", metrics: new { underrun_packets = 11 });
            sendEntered.TrySetResult();
            await release.Task.WaitAsync(cancellation);
            if (sendFails) throw new IOException("Synthetic command write failure");
        };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(),
            timing: Fast with { Read = TimeSpan.FromSeconds(10) }, sessionRecords: _ => { });
        try
        {
            await controller.StartAsync(Pod(), Settings());
            await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
            var export = controller.DiagnosticSnapshotAsync();
            await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Until(() => controller.Snapshot.Metrics?.Underruns == 11);
            if (!sendFails)
            {
                process.Emit("standby");
                await Until(() => controller.Snapshot.State == PlaybackState.Standby);
            }
            release.TrySetResult();
            Assert.Null(await export.WaitAsync(TimeSpan.FromSeconds(2)));
            await controller.StopAsync();
            Assert.Null(await controller.DiagnosticSnapshotAsync());
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task AdaptiveConfirmationTimeoutRebuildsAtTheRequestedTargetWithoutSavingSettings()
    {
        var clock = new AdaptiveLatencyTests.ManualClock();
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(),
            timing: Fast with { Read = TimeSpan.FromSeconds(10) }, clock: clock);
        var settings = Settings(); settings.LatencyMode = "adaptive";
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "negotiated", receiver_id = "a", codec = "alac", transport = "realtime", timing = "ptp" });
        for (var i = 0; i < 3; i++) first.EmitData(new { @event = "warning", code = "timeline_reanchored", recovered = true });
        await Until(() => first.Commands.Any(c => c.Command == "set_lead"));
        Assert.Equal(50, controller.Snapshot.TargetLatency); Assert.Equal(60, controller.Snapshot.PendingLatency);
        clock.Advance(5.01);
        first.EmitData(new { @event = "capture_metrics", metrics = new { underrun_packets = 0 } });
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var start = second.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal(60, start.Integer("latency_ms"));
        Assert.Equal(60, start.GetProperty("peers")[0].GetProperty("profile").Integer("latency_ms"));
        Assert.Equal(50, start.Integer("adaptive_initial_latency_ms"));
        Assert.Equal(60, controller.Snapshot.TargetLatency); Assert.Null(controller.Snapshot.PendingLatency);
        Assert.Equal("adaptive", settings.LatencyMode); Assert.Equal(50, settings.Latency(Pod()));
    }
    [Fact]
    public async Task AdaptiveRebuildBudgetStopsEvenWhenEachAttemptWasStreaming()
    {
        var first = new FakeConnection { SupportsAdaptiveLead = false };
        var second = new FakeConnection { SupportsAdaptiveLead = false };
        var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(10) });
        var settings = Settings(); settings.LatencyMode = "adaptive"; settings.MaxReconnectAttempts = 1;
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        foreach (var process in new[] { first, second })
        {
            await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
            process.EmitData(new { @event = "negotiated", receiver_id = "a", codec = "alac", transport = "realtime", timing = "ptp" });
            for (var i = 0; i < 3; i++) process.EmitData(new { @event = "warning", code = "timeline_reanchored", recovered = true });
        }
        await Until(() => controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal("adaptive_recovery_exhausted", controller.Snapshot.Diagnostics?.LastFault?.Code);
        Assert.Equal(2, factory.OpenCount);
        Assert.DoesNotContain(first.Commands, c => c.Command == "set_lead");
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdaptiveConfirmationDeadlineRebuildsWhenEngineStopsReporting(bool wakeEarly)
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var events = new ConcurrentQueue<string>();
        var clock = new ManualDeadlineClock();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), log: events.Enqueue,
            timing: Fast with { Read = TimeSpan.FromSeconds(10) }, clock: clock);
        var settings = Settings(); settings.LatencyMode = "adaptive";
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "negotiated", receiver_id = "a", codec = "alac", transport = "realtime", timing = "ptp" });
        for (var i = 0; i < 3; i++) first.EmitData(new { @event = "warning", code = "timeline_reanchored", recovered = true });
        await Until(() => controller.Snapshot.PendingLatency == 60);
        // Wait until the event reader has armed its timer, rather than racing
        // the separate timeout used while sending the lead command.
        await first.LeadReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (wakeEarly)
        {
            var reads = Volatile.Read(ref first.ReadCount);
            clock.WakeAfter(TimeSpan.FromMilliseconds(4975));
            await Until(() => Volatile.Read(ref first.ReadCount) > reads || controller.Snapshot.State == PlaybackState.Error);
            Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
            Assert.Equal(60, controller.Snapshot.PendingLatency);
            Assert.False(second.Started.Task.IsCompleted);
        }
        // No metrics, errors or acknowledgements: the reader's own deadline must
        // still enter adaptive recovery. Advance virtual time instead of waiting
        // five real seconds and depending on the machine's timer resolution.
        clock.WakeAfter(TimeSpan.FromMilliseconds(wakeEarly ? 25 : 5000));
        try { await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException)
        {
            throw new Xunit.Sdk.XunitException($"State: {controller.Snapshot.State}; fault: {controller.Snapshot.Diagnostics?.LastFault}\n{string.Join('\n', events)}");
        }
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(60, controller.Snapshot.TargetLatency);
        Assert.Equal("adaptive_rebuild", controller.Snapshot.Diagnostics?.LastFault?.Code);
    }
    [Fact]
    public async Task DiagnosticsWithoutPlaybackDoNotSpawnAnEmptyEngine()
    {
        var factory = new FakeFactory();
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        Assert.Null(await DiagnosticExport.SnapshotAsync(controller));
        Assert.Equal(0, factory.OpenCount);
    }
    [Fact]
    public async Task MetadataCollectedBeforeConnectingIsSentWhenPlaybackStarts()
    {
        var process = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.PublishNowPlayingAsync(new("Song", "Artist", "", "", true, 10000, 1000));
        await controller.StartAsync(Pod(), Settings());
        await Until(() => process.Commands.Any(c => c.Command == "set_now_playing"));
        Assert.Equal("Song", process.Commands.Single(c => c.Command == "set_now_playing").Parameters.Text("title"));
    }
    [Fact]
    public async Task ClosingTheMediaSourceKeepsTheDisplayAndForgetsTheTrackForTheNextSession()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(),
            timing: Fast with { Read = SessionTiming.Default.Read });
        await controller.PublishNowPlayingAsync(new("Song", "Artist", "", "", true, 10000, 1000));
        await controller.StartAsync(Pod(), Settings());
        await Until(() => first.Commands.Any(c => c.Command == "set_now_playing"));
        controller.ClearNowPlaying();
        await controller.StopAsync();
        Assert.Single(first.Commands, c => c.Command == "set_now_playing");
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        // This later event can only be processed after the streaming replay finished.
        second.EmitData(new { @event = "warning", code = "test_marker", channel = "test", message = "Marker" });
        await Until(() => controller.Snapshot.Diagnostics?.Warnings?.Any(w => w.Code == "test_marker") == true);
        Assert.DoesNotContain(second.Commands, c => c.Command == "set_now_playing");
    }

    [Fact]
    public async Task SoundGlowIsOptInAndReceiverRejectionDoesNotFailAudioSession()
    {
        var process = new FakeConnection();
        var logs = new ConcurrentQueue<string>();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), logs.Enqueue,
            Fast with { Read = SessionTiming.Default.Read });
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendSoundGlowTestAsync("red"));
        await Assert.ThrowsAsync<ArgumentException>(() => controller.SendSoundGlowTestAsync("rainbow"));
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_sound_glow");
        await controller.SendSoundGlowTestAsync("red");
        await controller.SendSoundGlowTestAsync("blue");
        var commands = process.Commands.Where(c => c.Command == "set_sound_glow").ToArray();
        Assert.Equal(2, commands.Length);
        Assert.Equal("red", commands[0].Parameters.Text("palette"));
        Assert.Equal("blue", commands[1].Parameters.Text("palette"));
        Assert.True(commands[1].Parameters.Integer("sequence") > commands[0].Parameters.Integer("sequence"));
        var feedback = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.SoundGlowFeedback += item => feedback.TrySetResult(item);
        process.EmitData(new { @event = "sound_glow_result", sequence = commands[1].Parameters.Integer("sequence"), accepted = false, part = "metadata", message = "415 Unsupported Media Type" });
        var item = await feedback.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(item.Boolean("accepted"));
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Contains(logs, line => line.Contains("415 Unsupported Media Type"));
        await controller.StopAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendSoundGlowTestAsync("green"));
    }
    [Fact]
    public async Task UnsupportedSoundGlowDoesNotPreventPlayback()
    {
        var process = new FakeConnection { SupportsSoundGlow = false };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast with { Read = SessionTiming.Default.Read });
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.False(controller.SoundGlowSupported);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendSoundGlowTestAsync("red"));
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_sound_glow");
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
    }

    [Fact]
    public async Task PlayerArtworkIsOptInDeduplicatedAndScopedToTheStream()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast with { Read = SessionTiming.Default.Read });
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Null(controller.PlayerArtworkGeneration);
        var song = new NowPlaying("Real title", "Artist", "", "", true, 10000, 1000);
        await controller.SetFollowPlayerArtworkAsync(true);
        var generation = controller.PlayerArtworkGeneration;
        Assert.NotNull(generation);
        var cover = song with { ArtworkJpeg = [0xff, 0xd8, 0xff, 0xd9], ArtworkGeneration = generation };
        await controller.PublishNowPlayingAsync(cover);
        await controller.PublishNowPlayingAsync(cover with { PositionMs = 4000 });
        var sent = first.Commands.Where(c => c.Command == "set_sound_glow").ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Equal(cover.ArtworkJpeg, sent[1].Parameters.GetProperty("track").GetProperty("jpeg").GetBytesFromBase64());
        await controller.PublishNowPlayingAsync(song with { Title = "No artwork", ArtworkGeneration = generation });
        Assert.Equal(JsonValueKind.Null, first.Commands.Last(c => c.Command == "set_sound_glow").Parameters.GetProperty("track").ValueKind);
        first.EmitData(new { @event = "standby", reason = "silence" });
        await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        first.EmitData(new { @event = "streaming" });
        await Until(() => controller.PlayerArtworkGeneration.HasValue && controller.PlayerArtworkGeneration != generation);
        int count = first.Commands.Count(c => c.Command == "set_sound_glow");
        await controller.PublishNowPlayingAsync(cover);
        Assert.Equal(count, first.Commands.Count(c => c.Command == "set_sound_glow"));
        await controller.PublishNowPlayingAsync(cover with { ArtworkGeneration = controller.PlayerArtworkGeneration });
        Assert.Equal(count + 1, first.Commands.Count(c => c.Command == "set_sound_glow"));
        await controller.StopAsync();
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.NotEqual(generation, controller.PlayerArtworkGeneration);
        await controller.PublishNowPlayingAsync(cover);
        Assert.DoesNotContain(second.Commands, c => c.Command == "set_sound_glow");
        await controller.SendSoundGlowTestAsync("blue");
        Assert.False(controller.FollowPlayerArtwork);
        await controller.PublishNowPlayingAsync(cover);
        Assert.Single(second.Commands, c => c.Command == "set_sound_glow");
    }

    [Fact]
    public async Task StopCancelsBlockedSoundGlowAndQueuedRequests()
    {
        var process = new FakeConnection();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.BeforeSend = async (command, cancellation) =>
        {
            if (command.Command != "set_sound_glow") return;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        };
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast with { Read = SessionTiming.Default.Read });
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var first = controller.SendSoundGlowTestAsync("red");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = controller.SendSoundGlowTestAsync("blue");
        await controller.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_sound_glow");
    }

    [Fact]
    public async Task SoundGlowFiltersOldSequencesAndSessionsAndResetsOnReconnect()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast with { Read = SessionTiming.Default.Read });
        var received = new ConcurrentQueue<JsonElement>();
        controller.SoundGlowFeedback += received.Enqueue;
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        await controller.SendSoundGlowTestAsync("red");
        var oldSequence = first.Commands.Single(c => c.Command == "set_sound_glow").Parameters.Integer("sequence");
        await controller.SendSoundGlowTestAsync("blue");
        var sequence = first.Commands.Last(c => c.Command == "set_sound_glow").Parameters.Integer("sequence");
        first.EmitData(new { @event = "sound_glow_result", sequence = oldSequence });
        first.EmitData(new { @event = "sound_glow_result", sequence }, "old-session");
        first.EmitData(new { @event = "sound_glow_result", sequence, host = "127.0.0.1", accepted = true });
        first.EmitData(new { @event = "sound_glow_result", sequence, host = "127.0.0.2", accepted = false });
        await Until(() => received.Count == 2);
        Assert.Equal(new[] { "127.0.0.1", "127.0.0.2" }, received.Select(e => e.Text("host")));
        await controller.StopAsync();
        Assert.False(controller.SoundGlowSupported);
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.True(controller.SoundGlowSupported);
        Assert.DoesNotContain(second.Commands, c => c.Command == "set_sound_glow");
        await controller.PublishNowPlayingAsync(new("Normal song", "Artist", "", "", true, 10000, 1000));
        Assert.Contains(second.Commands, c => c.Command == "set_now_playing" && c.Parameters.Text("title") == "Normal song");
    }

    [Fact]
    public async Task ClockStartupFailureRetainsPerPeerDiagnosticsAndEnginePathInLog()
    {
        var process = new FakeConnection(autoReady: false);
        var logs = new ConcurrentQueue<string>();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(),
            logs.Enqueue, Fast with { Connect = TimeSpan.FromSeconds(10) });
        await controller.StartAsync(Pod(), Settings());
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        process.EmitData(new
        {
            @event = "clock_status", phase = "starting",
            engine_path = @"C:\Users\Test\AppData\Local\AirFlash\engine\hash\airflash-engine.exe",
            members = new[] { new { host = "127.0.0.1", mode = "receiver", phase = "waiting_sync_pair", ready = false } },
            network = new { event_received = 4, general_received = 6 }
        });
        process.EmitData(new
        {
            @event = "error", code = "clock_not_ready", channel = "clock", host = "127.0.0.1",
            retryable = true, message = "PTP exchange did not become ready: 127.0.0.1 (waiting_sync_pair)."
        });
        await Until(() => controller.Snapshot.State == PlaybackState.Error && process.Disposed);
        var diagnostics = controller.Snapshot.Diagnostics!;
        Assert.Equal("127.0.0.1", diagnostics.LastFault!.Host);
        var status = diagnostics.ClockStatus!.Value;
        Assert.Equal("waiting_sync_pair", status.GetProperty("members")[0].Text("phase"));
        Assert.Equal(6, status.GetProperty("network").Integer("general_received"));
        Assert.Contains(logs, line => line.Contains("Session failure:") &&
            line.Contains("airflash-engine.exe") && line.Contains("waiting_sync_pair"));
    }

    [Fact]
    public async Task NegotiatedReceiverProfileIsLoggedWithClockRole()
    {
        var process = new FakeConnection();
        var logs = new ConcurrentQueue<string>();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(),
            logs.Enqueue, timing: Fast);
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new
        {
            @event = "negotiated", receiver_id = "a", host = "127.0.0.1", port = 7000,
            codec = "alac", transport = "realtime", timing = "ptp", clock_role = "follow",
            sample_rate = 44100, channel = "stereo", sync_offset_ms = 0
        });
        await Until(() => logs.Any(line => line.Contains("Receiver negotiated", StringComparison.Ordinal)));
        Assert.Contains(logs, line => line.Contains("clock_role follow") && line.Contains("alac") && line.Contains("44100 Hz"));
    }

    [Fact]
    public async Task CustomLatencyCaptureAndTransportDeltasSurviveFaultAndResetOnRetry()
    {
        var first = new FakeConnection();
        var second = new FakeConnection();
        var settings = Settings();
        settings.LatencyMode = "custom";
        settings.CustomBufferMs = 150;
        settings.ForceReconnect = true;
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(),
            timing: Fast, sessionRecords: _ => { });
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(150, controller.Snapshot.TargetLatency);

        first.Emit("capture_metrics", metrics: new { underrun_packets = 1 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 1);
        Assert.Null(controller.Snapshot.Metrics!.PaddedFrames);
        first.Emit("capture_metrics", metrics: new { underrun_packets = 1, padded_frames = 0, fully_padded_packets = 0 });
        first.Emit("capture_metrics", metrics: new { underrun_packets = 2, padded_frames = 352, fully_padded_packets = 1 });
        first.EmitData(new { @event = "transport_metrics", session_epoch = 1, skipped_packets = 0 });
        first.EmitData(new { @event = "transport_metrics", session_epoch = 1, skipped_packets = 2 });
        await Until(() => controller.Snapshot.Diagnostics?.CounterDeltaHistory?.Count == 2);
        var deltas = controller.Snapshot.Diagnostics!.CounterDeltaHistory!;
        Assert.Equal(352UL, deltas[0].Counters!["padded_frames"]);
        Assert.Equal(1UL, deltas[0].Counters!["fully_padded_packets"]);
        Assert.Equal(2UL, deltas[1].Counters!["skipped_packets"]);
        first.EmitData(new { @event = "error", code = "timeline_expired", retryable = true });
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(352UL, controller.Snapshot.Diagnostics!.CaptureBeforeFault?.PaddedFrames);
        Assert.Null(controller.Snapshot.Metrics);
        second.Emit("capture_metrics", metrics: new { padded_frames = 900 });
        second.Emit("capture_metrics", metrics: new { padded_frames = 901 });
        await Until(() => controller.Snapshot.Diagnostics?.CounterDeltaHistory?.Count == 3);
        var latest = controller.Snapshot.Diagnostics!.CounterDeltaHistory![2];
        Assert.Equal(2, latest.Attempt);
        Assert.Equal(1UL, Assert.Single(latest.Counters!).Value);
        Assert.Equal(2, deltas.Count);
    }

    private static Receiver Pod(string id = "a") => new(id, id, "127.0.0.1");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OneAutomaticRequestIsAdmittedFromIdleOrError(bool startInError)
    {
        var first = new FakeConnection(false);
        var attempt = new FakeConnection();
        var factory = new FakeFactory(startInError ? [first, attempt] : [attempt]);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast, sessionRecords: _ => { });
        if (startInError)
        {
            await controller.StartAsync(Pod(), Settings());
            await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            first.EmitData(new { @event = "error", code = "fixture", message = "synthetic failure", retryable = false });
            await Until(() => controller.Snapshot.State == PlaybackState.Error);
        }
        var request = controller.CaptureAutomaticRequest();
        Assert.True(await controller.TryStartAutomaticAsync(request, Pod(), Settings()));
        Assert.False(await controller.TryStartAutomaticAsync(request, Pod("other"), Settings()));
        await attempt.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("automatic", Assert.Single(attempt.Commands, c => c.Command == "start").Parameters.Text("intent"));
        Assert.True(attempt.Commands.Single(c => c.Command == "start").Parameters.Boolean("wait_for_release"));
        Assert.Equal("a", controller.Snapshot.Receiver?.Id);
        Assert.Equal(startInError ? 2 : 1, factory.OpenCount);
    }

    [Fact]
    public async Task AutomaticStartWithOlderEngineOmitsReleaseWait()
    {
        var engine = new FakeConnection { SupportsReleaseWait = false };
        await using var controller = new SessionController(new FakeFactory(engine), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings(), SessionStartIntent.Automatic);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var start = Assert.Single(engine.Commands, c => c.Command == "start").Parameters;
        Assert.Equal("automatic", start.Text("intent"));
        Assert.False(start.TryGetProperty("wait_for_release", out _));
    }

    [Fact]
    public async Task ReleaseWaitExtendsConnectDeadlineOnlyOnceAndDoesNotLatchWarnings()
    {
        var clock = new ManualDeadlineClock();
        var logs = new ConcurrentQueue<string>();
        var engine = new FakeConnection(false);
        await using var controller = new SessionController(new FakeFactory(engine), new FakeAudio(), logs.Enqueue,
            SessionTiming.Default, clock: clock);
        await controller.StartAsync(Pod(), Settings(), SessionStartIntent.Automatic);
        await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        engine.Emit("resuming");
        for (var i = 0; i < 2; i++)
            engine.EmitData(new { @event = "warning", code = "automatic_start_probe", waiting_for_release = true });
        await Until(() => logs.Count(s => s.Contains("automatic_start_probe")) == 2 && clock.ArmedDelay is not null);
        Assert.InRange(clock.ArmedDelay!.Value.TotalSeconds, 80, 85);
        engine.Emit("streaming");
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Empty(controller.Snapshot.Diagnostics!.Warnings ?? []);
        Assert.False(controller.RequiresManualReconnect);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("pair")]
    [InlineData("play")]
    [InlineData("changed")]
    public async Task AutomaticAdmissionRechecksUserIntentAndEligibilityAfterCleanup(string change)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = new FakeAudio { RestoreEntered = entered, RestoreGate = release };
        var engine = new FakeConnection();
        var playbackAfterPair = new FakeConnection();
        var factory = change == "pair" ? new FakeFactory(engine, playbackAfterPair) : new FakeFactory(engine);
        await using var controller = new SessionController(factory, audio, timing: Fast, sessionRecords: _ => { });
        var eligible = true;
        var request = controller.CaptureAutomaticRequest();
        var admission = controller.TryStartAutomaticAsync(request, Pod("old"), Settings(), () => Volatile.Read(ref eligible));
        Task explicitCommand = Task.CompletedTask;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            explicitCommand = change switch
            {
                "stop" => controller.StopAsync(),
                "pair" => controller.PairAsync(Pod("new"), Settings(), (_, _) => Task.FromResult<string?>("1234")),
                "play" => controller.StartAsync(Pod("new"), Settings()),
                _ => Task.CompletedTask
            };
            if (change == "changed") Volatile.Write(ref eligible, false);
        }
        finally { release.TrySetResult(); }
        Assert.False(await admission.WaitAsync(TimeSpan.FromSeconds(3)));
        await explicitCommand.WaitAsync(TimeSpan.FromSeconds(3));
        if (change == "pair")
        {
            await playbackAfterPair.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("pair", Assert.Single(engine.Commands, c => c.Command is "pair" or "start").Command);
            Assert.Single(engine.Commands, c => c.Command == "pair_pin");
            Assert.Equal("start", Assert.Single(playbackAfterPair.Commands, c => c.Command is "pair" or "start").Command);
            Assert.Equal("new", controller.Snapshot.Receiver?.Id);
            Assert.Equal(2, factory.OpenCount);
        }
        else if (change == "play")
        {
            await engine.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("start", Assert.Single(engine.Commands, c => c.Command is "start" or "pair").Command);
            Assert.Equal("new", controller.Snapshot.Receiver?.Id);
            Assert.Equal(1, factory.OpenCount);
        }
        else
        {
            Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
            Assert.Equal(0, factory.OpenCount);
        }
    }
    private static AppSettings Settings() => new() { LatencyMode = "normal", AutoConnectOnDiscover = false, ForceReconnect = false, MasterVolume = 10 };
    private static readonly SessionTiming Fast = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10));
    private static EqualizerSettings Sound(double gain) { var eq = new EqualizerSettings { Enabled = true }; eq.SetBand(0, gain); return eq; }
    private static double EqGain(EngineCommand command) => command.Parameters.GetProperty("equalizer").GetProperty("band_gains_db")[0].GetDouble();
    [Fact]
    public async Task EqualizerStartsFromSavedSettingsAndDebouncesWithoutRestarting()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.Equalizer = Sound(2);
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(2, EqGain(process.Commands.Single(c => c.Command == "start")));
        var count = process.Commands.Count(c => c.Command == "set_equalizer"); var owner = Guid.NewGuid();
        var edits = Enumerable.Range(1, 10).Select(i => controller.PreviewEqualizerAsync(owner, Sound(i))).ToArray();
        await Task.WhenAll(edits);
        Assert.Equal(count + 1, process.Commands.Count(c => c.Command == "set_equalizer"));
        Assert.Equal(10, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
        Assert.Equal(2, settings.Equalizer.BandGainsDb[0]); Assert.Equal(1, factory.OpenCount);
        settings.MasterVolume = 45; await controller.UpdateSettingsAsync(settings);
        Assert.Equal(10, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
        await controller.ClearEqualizerPreviewAsync(owner);
        Assert.Equal(2, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
    }
    [Fact]
    public async Task EqualizerRollbackUsesLastApplyAndOldOwnerCannotClearNewPreview()
    {
        var process = new FakeConnection();
        // This fixture owns cancellation explicitly; a quiet fake's one-second
        // inactivity deadline is a different scenario, covered separately below.
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(),
            timing: Fast with { Read = SessionTiming.Default.Read });
        var settings = Settings(); await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var oldOwner = Guid.NewGuid(); var newOwner = Guid.NewGuid();
        await controller.PreviewEqualizerAsync(oldOwner, Sound(4)); settings.Equalizer = Sound(4);
        await controller.UpdateSettingsAsync(settings); await controller.ClearEqualizerPreviewAsync(oldOwner);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.BeforeSend = async (command, cancellation) =>
        {
            if (command.Command != "set_equalizer" || EqGain(command) != 7) return;
            entered.TrySetResult(); await release.Task.WaitAsync(cancellation);
        };
        var pending = controller.PreviewEqualizerAsync(oldOwner, Sound(7));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await controller.ClearEqualizerPreviewAsync(oldOwner).WaitAsync(TimeSpan.FromSeconds(5));
            await pending;
        }
        finally { release.TrySetResult(); process.BeforeSend = null; }
        Assert.DoesNotContain(process.Commands, command => command.Command == "set_equalizer" && EqGain(command) == 7);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(4, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
        await controller.PreviewEqualizerAsync(newOwner, Sound(9));
        var count = process.Commands.Count;
        await controller.ClearEqualizerPreviewAsync(oldOwner);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(count, process.Commands.Count);
        Assert.Equal(9, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
        await controller.ClearEqualizerPreviewAsync(newOwner);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(4, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
    }
    [Fact]
    public async Task EqualizerPreviewAfterReadTimeoutIsRetainedForTheNextAttempt()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(),
            timing: Fast with { Read = TimeSpan.FromMilliseconds(50) });
        var expired = new TaskCompletionSource<SessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(SessionSnapshot snapshot)
        {
            if (snapshot.State == PlaybackState.Error) expired.TrySetResult(snapshot);
            if (snapshot.State == PlaybackState.Streaming && snapshot.Receiver?.Id == "b") restarted.TrySetResult();
        }
        controller.Changed += Changed;
        try
        {
            var settings = Settings(); settings.Equalizer = Sound(4);
            await controller.StartAsync(Pod(), settings);
            var failure = await expired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(L.Get("The audio engine response timed out."), failure.Diagnostics?.LastFault?.Message);
            Assert.Equal("host_error", failure.Diagnostics?.LastFault?.Code);
            Assert.Equal("desktop", failure.Diagnostics?.LastFault?.Channel);
            Assert.True(first.Disposed);
            var count = first.Commands.Count;
            var oldOwner = Guid.NewGuid(); var newOwner = Guid.NewGuid();
            await controller.PreviewEqualizerAsync(oldOwner, Sound(7));
            await controller.PreviewEqualizerAsync(newOwner, Sound(9));
            await controller.ClearEqualizerPreviewAsync(oldOwner);
            Assert.Equal(count, first.Commands.Count);
            Assert.Equal(4, EqGain(first.Commands.Last(command => command.Command == "set_equalizer")));
            await controller.StartAsync(Pod("b"), settings);
            await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(9, EqGain(second.Commands.Single(command => command.Command == "start")));
        }
        finally { controller.Changed -= Changed; }
    }
    [Fact]
    public async Task ContinuousEqualizerDraggingSendsWhileInputIsStillChanging()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var count = process.Commands.Count(c => c.Command == "set_equalizer"); var owner = Guid.NewGuid();
        var edits = new List<Task>();
        for (var i = 1; i <= 10; i++) { edits.Add(controller.PreviewEqualizerAsync(owner, Sound(i))); await Task.Delay(20); }
        Assert.True(process.Commands.Count(c => c.Command == "set_equalizer") >= count + 2);
        await Task.WhenAll(edits); Assert.Equal(10, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
    }
    [Fact]
    public async Task EqualizerPreviewSurvivesReconnectAndReceiverSwitch()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var third = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second, third), new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.PreviewEqualizerAsync(Guid.NewGuid(), Sound(6));
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(6, EqGain(first.Commands.Single(c => c.Command == "start")));
        first.Emit("error", message: "network lost"); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(6, EqGain(second.Commands.Single(c => c.Command == "start")));
        await controller.StartAsync(Pod("other"), settings); await third.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(6, EqGain(third.Commands.Single(c => c.Command == "start")));
    }
    [Fact]
    public async Task EqualizerErrorsStayNonfatalAndIgnoreObsoleteSequences()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var feedback = new ConcurrentQueue<string?>(); controller.EqualizerFeedback += feedback.Enqueue;
        await controller.PreviewEqualizerAsync(Guid.NewGuid(), Sound(4));
        var sequence = process.Commands.Last(c => c.Command == "set_equalizer").Parameters.Integer("sequence");
        process.EmitData(new { @event = "equalizer_error", sequence = sequence - 1, message = "obsolete" });
        process.EmitData(new { @event = "equalizer_error", sequence, message = "invalid equalizer" });
        await Until(() => feedback.Contains("invalid equalizer"));
        Assert.DoesNotContain("obsolete", feedback); Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        process.EmitData(new { @event = "equalizer_changed", sequence }); await Until(() => feedback.Contains(null));
    }
    [Fact]
    public async Task IdentityUpgradeRetainsStreamAndUsesMigratedStandbySetting()
    {
        var connection = new FakeConnection(); var factory = new FakeFactory(connection);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.StandbyEnabled = true; settings.Options("old").StandbySeconds = 5; settings.Options("old").LatencyMode = "realtime";
        await controller.StartAsync(Pod("old"), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        connection.EmitData(new { @event = "negotiated", receiver_id = "old", host = "127.0.0.1", port = 7000, codec = "alac", timing = "ptp", clock_role = "follow" });
        connection.EmitData(new { @event = "capture_metrics", metrics = new { input_rate = 48000 } });
        await Until(() => controller.Snapshot.Diagnostics?.Negotiated?.Count == 1);
        ReceiverCatalog.ApplyMigrations(settings, new Dictionary<string, string> { ["old"] = "new" });
        await controller.UpdateReceiverAsync(Pod("new"), settings);
        Assert.Equal(1, factory.OpenCount); Assert.Equal("new", controller.Snapshot.Receiver!.Id); Assert.Equal(120, controller.Snapshot.TargetLatency);
        var negotiated = Assert.Single(controller.Snapshot.Diagnostics!.Negotiated!);
        Assert.Equal("new", negotiated.Text("receiver_id")); Assert.Equal("follow", negotiated.Text("clock_role"));
        Assert.Equal(5, connection.Commands.Last(c => c.Command == "set_standby").Parameters.Number("silence_seconds"));
        connection.EmitData(new { @event = "standby", reason = "silence" });
        await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        Assert.Equal(1, factory.OpenCount); Assert.False(connection.Disposed);
    }
    [Fact]
    public async Task IdentityUpgradeWithChangedLatencyRestartsOnlyOnce()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); await controller.StartAsync(Pod("old"), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.Options("new").LatencyMode = "realtime";
        await controller.UpdateReceiverAsync(Pod("new"), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(2, factory.OpenCount); Assert.Equal(120, second.Commands.Single(c => c.Command == "start").Parameters.Number("latency_ms"));
    }
    [Fact]
    public async Task ReorderingRenamedStereoMembersDoesNotRestartTransport()
    {
        var connection = new FakeConnection(); var factory = new FakeFactory(connection);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var pair = Pod("stereo:pair") with { Members = [Pod("old-a"), Pod("old-b") with { Address = "127.0.0.2" }] };
        await controller.StartAsync(pair, Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var updated = pair with { Members = [pair.Members[1] with { Id = "new-a" }, pair.Members[0] with { Id = "new-b" }] };
        await controller.UpdateReceiverAsync(updated, Settings());
        Assert.Equal(1, factory.OpenCount); Assert.Equal("new-a", controller.Snapshot.Receiver!.Members[0].Id);
    }
    [Fact]
    public async Task PassiveStereoRefreshRetainsTransportAcrossLeaderAndIdentityChanges()
    {
        var connection = new FakeConnection(); var factory = new FakeFactory(connection); var logs = new ConcurrentQueue<string>();
        await using var controller = new SessionController(factory, new FakeAudio(), logs.Enqueue, Fast);
        var left = Pod("left") with { IsLeader = true }; var right = Pod("right") with { Address = "127.0.0.2" };
        var pair = Pod("stereo:pair") with { StereoId = "pair", Members = [left, right] };
        await controller.StartAsync(pair, Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var commands = connection.Commands.Count;
        var migrations = new Dictionary<string, string> { ["left"] = "new-left", ["right"] = "new-right" };
        for (var i = 0; i < 20; i++)
        {
            var next = pair with { Name = "Renamed pair", Members = [right with { Id = "new-right", IsLeader = i % 2 == 0 }, left with { Id = "new-left", IsLeader = i % 2 != 0, Features = 42 }] };
            await controller.RefreshReceiverAsync(next, controller.Snapshot, migrations);
        }
        Assert.Equal(1, factory.OpenCount); Assert.False(connection.Disposed); Assert.Equal(commands, connection.Commands.Count);
        Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State); Assert.Equal(0, controller.Snapshot.Diagnostics!.ReconnectCount);
        Assert.Equal("Renamed pair", controller.Snapshot.Receiver!.Name);
        Assert.Equal("new-left", controller.Snapshot.Receiver.Members[0].Id); Assert.True(controller.Snapshot.Receiver.Members[0].IsLeader);
        Assert.Null(controller.Snapshot.Receiver.Members[0].Features);
        Assert.Contains(logs, message => message.Contains("Discovery refresh retained transport"));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassiveAddressRefreshIsUsedOnlyOnPermittedRetry(bool returnToOriginal)
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var changed = Pod() with { Address = "127.0.0.2" };
        await controller.RefreshReceiverAsync(changed, controller.Snapshot, new Dictionary<string, string>());
        if (returnToOriginal) await controller.RefreshReceiverAsync(Pod(), controller.Snapshot, new Dictionary<string, string>());
        // A subsequent incomplete snapshot must not erase the last complete target.
        await controller.RefreshReceiverAsync(changed with { Online = false }, controller.Snapshot, new Dictionary<string, string>());
        Assert.Equal(1, factory.OpenCount); Assert.False(first.Disposed); Assert.Equal("127.0.0.1", controller.Snapshot.Receiver!.Address);
        first.EmitData(new { @event = "error", code = "peer_closed", retryable = true, message = "lost transport" });
        await Until(() => factory.OpenCount == 2 && controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(returnToOriginal ? "127.0.0.1" : "127.0.0.2", second.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].Text("host"));
        Assert.Equal(1, controller.Snapshot.Diagnostics!.ReconnectCount);
    }
    [Fact]
    public async Task PassiveRefreshDoesNotEnableOrdinaryRetryOrRestartAfterStop()
    {
        var first = new FakeConnection(); var factory = new FakeFactory(first);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var expected = controller.Snapshot; var next = Pod() with { Address = "127.0.0.2" };
        await controller.RefreshReceiverAsync(next, expected, new Dictionary<string, string>());
        first.EmitData(new { @event = "error", code = "peer_closed", retryable = true, message = "lost transport" });
        await Until(() => first.Disposed && controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal(1, factory.OpenCount); Assert.Equal(0, controller.Snapshot.Diagnostics!.ReconnectCount);
        await controller.StopAsync(); await controller.RefreshReceiverAsync(next, expected, new Dictionary<string, string>());
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State); Assert.Null(controller.Snapshot.Receiver);
    }
    [Fact]
    public async Task DelayedDiscoveryCannotModifyNewPlaybackOfTheSameReceiver()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var obsolete = controller.Snapshot;
        await controller.StartAsync(Pod(), Settings()); await Until(() => second.Started.Task.IsCompleted && controller.Snapshot.State == PlaybackState.Streaming);
        await controller.RefreshReceiverAsync(Pod() with { Name = "Stale", Address = "127.0.0.2" }, obsolete, new Dictionary<string, string>());
        Assert.False(await controller.StopForDiscoveryConflictAsync(obsolete));
        Assert.Equal("a", controller.Snapshot.Receiver!.Name); Assert.Equal(2, factory.OpenCount); Assert.False(second.Disposed);
    }
    [Fact]
    public async Task PassiveRefreshCannotModifyPairing()
    {
        var pair = new FakeConnection(); var factory = new FakeFactory(pair); var pin = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.PairAsync(Pod(), Settings(), (_, token) => pin.Task.WaitAsync(token));
        await Until(() => pair.Commands.Any(c => c.Command == "pair"));
        await controller.RefreshReceiverAsync(Pod() with { Name = "Stale" }, controller.Snapshot, new Dictionary<string, string>());
        Assert.False(await controller.StopForDiscoveryConflictAsync(controller.Snapshot));
        Assert.Equal(PlaybackState.Pairing, controller.Snapshot.State); Assert.Equal("a", controller.Snapshot.Receiver!.Name);
        await controller.StopAsync();
    }
    [Fact]
    public async Task QueuedDiscoveryChecksOwnershipAfterAcquiringLifecycleLock()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var obsolete = controller.Snapshot;
        first.GainGate = new(TaskCreationOptions.RunContinuationsAsynchronously); first.GainEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var gain = controller.SetMutedAsync(true); await first.GainEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
            var start = controller.StartAsync(Pod(), Settings());
            var refresh = controller.RefreshReceiverAsync(Pod() with { Name = "Stale", Address = "127.0.0.2" }, obsolete, new Dictionary<string, string>());
            first.GainGate.TrySetResult(); await Task.WhenAll(gain, start, refresh);
            await Until(() => second.Started.Task.IsCompleted && controller.Snapshot.State == PlaybackState.Streaming);
            Assert.Equal("a", controller.Snapshot.Receiver!.Name); Assert.Equal("127.0.0.1", controller.Snapshot.Receiver.Address);
            Assert.Equal(2, factory.OpenCount); Assert.False(second.Disposed);
        }
        finally { first.GainGate.TrySetResult(); }
    }
    [Fact]
    public async Task PassiveSoftwareIdentityRefreshRetainsLiveMemberVolumeRouting()
    {
        var connection = new FakeConnection(); var factory = new FakeFactory(connection); var (receiver, settings) = SoftwareGroup();
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        connection.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 28, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.MemberVolumes?.ContainsKey("a") == true);
        var next = receiver with { Members = [receiver.Members[1], receiver.Members[0] with { Id = "new-a" }] };
        await controller.RefreshReceiverAsync(next, controller.Snapshot, new Dictionary<string, string> { ["a"] = "new-a" });
        Assert.Equal(28, controller.Snapshot.MemberVolumes!["new-a"].Actual); Assert.False(controller.Snapshot.MemberVolumes.ContainsKey("a"));
        var edit = controller.SetDeviceVolumeAsync("new-a", 55); await Until(() => connection.Commands.Any(c => c.Command == "set_device_volume"));
        Assert.Equal("127.0.0.1", connection.Commands.Single(c => c.Command == "set_device_volume").Parameters.Text("host"));
        Assert.Equal(1, factory.OpenCount); await controller.StopAsync(); await edit;
    }
    [Fact]
    public async Task PassiveIdentityMigrationPreservesEffectiveSettingsAndLiveUpdatesStayHot()
    {
        var connection = new FakeConnection(); var factory = new FakeFactory(connection);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.StandbyEnabled = true; settings.Options("old").StandbySeconds = 5; settings.Options("old").LatencyMode = "realtime";
        await controller.StartAsync(Pod("old"), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var count = connection.Commands.Count(c => c.Command == "set_standby");
        var migrations = new Dictionary<string, string> { ["old"] = "new" };
        connection.EmitData(new { @event = "negotiated", receiver_id = "old", host = "127.0.0.1", port = 7000, codec = "alac", timing = "ptp", clock_role = "follow" });
        connection.EmitData(new { @event = "capture_metrics", metrics = new { input_rate = 48000 } });
        await Until(() => controller.Snapshot.Diagnostics?.Negotiated?.Count == 1);
        await controller.RefreshReceiverAsync(Pod("new"), controller.Snapshot, migrations);
        Assert.Equal("new", Assert.Single(controller.Snapshot.Diagnostics!.Negotiated!).Text("receiver_id"));
        ReceiverCatalog.ApplyMigrations(settings, migrations); settings.MasterVolume = 25;
        await controller.UpdateSettingsAsync(settings); await controller.UpdateSettingsAsync(settings);
        Assert.Equal(1, factory.OpenCount); Assert.Equal(120, controller.Snapshot.TargetLatency);
        Assert.Equal(count, connection.Commands.Count(c => c.Command == "set_standby"));
        Assert.Equal(.25, connection.Commands.Last(c => c.Command == "set_gain").Parameters.Number("gain"));
        settings.Options("new").StandbySeconds = 20; await controller.UpdateSettingsAsync(settings);
        Assert.Equal(count + 1, connection.Commands.Count(c => c.Command == "set_standby")); Assert.Equal(1, factory.OpenCount);
    }
    [Fact]
    public async Task IgnoredNativeMemberProfilesCannotRebuildTheGroup()
    {
        var connection = new FakeConnection(); var factory = new FakeFactory(connection);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var pair = Pod("stereo:pair") with { Members = [Pod("left"), Pod("right") with { Address = "127.0.0.2" }] };
        var settings = Settings(); settings.Options(pair.Id).LatencyMode = "realtime";
        await controller.StartAsync(pair, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.Options("left").LatencyMode = "buffered"; settings.Options("right").Codec = "pcm"; settings.Options("left").Timing = "ntp";
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(1, factory.OpenCount); Assert.False(connection.Disposed);
        Assert.All(connection.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers").EnumerateArray(), peer => Assert.Equal(120, peer.GetProperty("profile").Number("latency_ms")));
    }
    [Theory]
    [InlineData("capture")]
    [InlineData("latency")]
    [InlineData("sample_rate")]
    [InlineData("codec")]
    [InlineData("transport")]
    [InlineData("timing")]
    public async Task ActualSettingsChangeRebuildsOnceWithLatestDiscoveredAddress(string field)
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second); var logs = new ConcurrentQueue<string>();
        await using var controller = new SessionController(factory, new FakeAudio(), logs.Enqueue, Fast);
        var settings = Settings(); await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        await controller.RefreshReceiverAsync(Pod() with { Address = "127.0.0.2" }, controller.Snapshot, new Dictionary<string, string>());
        switch (field)
        {
            case "capture": settings.CaptureMode = "endpoint"; settings.CaptureEndpoint = "endpoint"; break;
            case "latency": settings.LatencyMode = "buffered"; break;
            case "sample_rate": settings.Options("a").SampleRate = "48000"; break;
            case "codec": settings.Options("a").Codec = "pcm"; break;
            case "transport": settings.Options("a").Transport = "realtime"; break;
            case "timing": settings.Options("a").Timing = "ntp"; break;
        }
        await controller.UpdateSettingsAsync(settings); await Until(() => second.Started.Task.IsCompleted && controller.Snapshot.State == PlaybackState.Streaming);
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(2, factory.OpenCount); Assert.True(first.Disposed); Assert.False(second.Disposed);
        Assert.Equal("127.0.0.2", second.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].Text("host"));
        var restart = second.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal("automatic", restart.Text("intent"));
        Assert.True(restart.Boolean("wait_for_release"));
        Assert.Contains(logs, message => message.Contains("reason=settings_change") && message.Contains("changed_fields="));
    }
    [Fact]
    public async Task StartIsNonblockingAndStopCancelsPendingConnection()
    {
        var process = new FakeConnection(false); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()).WaitAsync(TimeSpan.FromSeconds(1)); await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(PlaybackState.Connecting, controller.Snapshot.State); await controller.StopAsync(); Assert.True(process.Disposed); Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
    }
    [Fact]
    public async Task GainPrecedesAudioAndIgnoresLegacyReceiverVolume()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.Options("a").Volume = 25; await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var command = process.Commands.Single(c => c.Command == "start"); Assert.Equal(.1, command.Parameters.Number("gain")); Assert.Equal(200, command.Parameters.Number("latency_ms"));
        Assert.Equal(44100, command.Parameters.Number("sample_rate"));
        Assert.True(command.Parameters.Boolean("bit_exact"));
        Assert.Equal(JsonValueKind.Array, command.Parameters.GetProperty("peers")[0].GetProperty("codecs").ValueKind);
    }
    [Fact]
    public async Task BitExactPassthroughDefaultsToOnAndFollowsTheSetting()
    {
        foreach (var enabled in new[] { true, false })
        {
            var process = new FakeConnection();
            await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
            var settings = Settings(); settings.BitExactPassthrough = enabled;
            await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
            Assert.Equal(enabled, process.Commands.Single(c => c.Command == "start").Parameters.Boolean("bit_exact"));
        }
    }
    [Fact]
    public async Task CaptureMetricsExposeTheChainAndLogItOncePerFormat()
    {
        var process = new FakeConnection(); var logs = new ConcurrentQueue<string>();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), logs.Enqueue, Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "capture_metrics", metrics = new { input_rate = 44100, input_format = "pcm16/44100/2ch", bit_exact = true, slips = 2 } });
        await Until(() => controller.Snapshot.Metrics?.InputFormat == "pcm16/44100/2ch");
        var metrics = controller.Snapshot.Metrics!;
        Assert.True(metrics.BitExact); Assert.Equal(2, metrics.Slips);
        Assert.Contains(logs, line => line.StartsWith("Audio chain:") && line.Contains("pcm16/44100/2ch") && line.Contains("bit-exact"));
        process.EmitData(new { @event = "capture_metrics", metrics = new { input_rate = 44100, input_format = "pcm16/44100/2ch", bit_exact = true, slips = 3 } });
        await Until(() => controller.Snapshot.Metrics?.Slips == 3);
        Assert.Single(logs, line => line.StartsWith("Audio chain:"));
    }
    [Fact]
    public async Task RememberedVolumeIsSentWhenTheEngineSupportsRestoration()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.Options("a").LastVolume = 37;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var peer = process.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0];
        Assert.Equal(37d, peer.Number("volume"));
    }
    [Fact]
    public async Task OldEngineAndFirstConnectionDoNotReceiveAVolume()
    {
        var settings = Settings(); settings.Options("a").LastVolume = 37;
        var old = new FakeConnection { SupportsInitialVolume = false };
        await using var oldController = new SessionController(new FakeFactory(old), new FakeAudio(), timing: Fast);
        await oldController.StartAsync(Pod(), settings); await Until(() => oldController.Snapshot.State == PlaybackState.Streaming);
        Assert.False(old.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].TryGetProperty("volume", out _));

        var fresh = new FakeConnection();
        await using var freshController = new SessionController(new FakeFactory(fresh), new FakeAudio(), timing: Fast);
        await freshController.StartAsync(Pod(), Settings()); await Until(() => freshController.Snapshot.State == PlaybackState.Streaming);
        Assert.False(fresh.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].TryGetProperty("volume", out _));
        Assert.DoesNotContain(fresh.Commands, c => c.Command == "set_device_volume");
    }
    [Fact]
    public async Task SoftwareGroupMembersRestoreTheirOwnRememberedVolumes()
    {
        var process = new FakeConnection();
        var (receiver, settings) = SoftwareGroup();
        settings.Options("a").LastVolume = 31; settings.Options("b").LastVolume = 62;
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var peers = process.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers").EnumerateArray().ToArray();
        Assert.Equal(31d, peers.Single(p => p.Text("receiver_id") == "a").Number("volume"));
        Assert.Equal(62d, peers.Single(p => p.Text("receiver_id") == "b").Number("volume"));
    }
    [Fact]
    public async Task DeviceVolumeReadIsAcceptedWhileConnecting()
    {
        var process = new FakeConnection(false);
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Connecting);
        // The engine session is assigned by hello, which runs on the background start task.
        // Emitting before it would carry an empty session id and be discarded by the read loop.
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 33, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 33);
        Assert.Equal(PlaybackState.Connecting, controller.Snapshot.State);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_device_volume");
    }
    [Fact]
    public async Task ChangingStreamRateRestartsSessionWithNewRate()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.Options("a").SampleRate = "48000";
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(48000, first.Commands.Single(c => c.Command == "start").Parameters.Number("sample_rate"));
        Assert.Equal(48000, controller.Snapshot.StreamRate);
        settings.Options("a").SampleRate = "44100"; await controller.UpdateSettingsAsync(settings); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, factory.OpenCount); Assert.Equal(44100, second.Commands.Single(c => c.Command == "start").Parameters.Number("sample_rate"));
    }
    [Fact]
    public async Task AutomaticRateUsesReceiverNegotiationBeforeStartingCapture()
    {
        var connection = new FakeConnection { ReceiverCapabilityResponse = new { @event = "receiver_capabilities", members = new[] { new { receiver_id = "a", host = "127.0.0.1", port = 7000, known = true, profiles = new[] { new { codec = "auto", transport = "auto", timing = "auto", sample_rate = 48000, selected_codec = "alac", selected_transport = "realtime", selected_timing = "ptp" } } } } } };
        await using var controller = new SessionController(new FakeFactory(connection), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var commands = connection.Commands.ToArray();
        Assert.True(Array.FindIndex(commands, c => c.Command == "get_receiver_capabilities") < Array.FindIndex(commands, c => c.Command == "start"));
        Assert.Equal(48000, commands.Single(c => c.Command == "start").Parameters.Number("sample_rate")); Assert.Equal(48000, controller.Snapshot.StreamRate);
        Assert.Equal("a", commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].Text("receiver_id"));
    }
    [Fact]
    public async Task CapabilityProbeAndStartUseTheSameCapturedMembers()
    {
        var members = new[] { Pod("first") with { Address = "192.0.2.010", IsLeader = true },
                              Pod("second") with { Address = "192.0.2.11", Port = 7001 } };
        var group = new Receiver("stereo:test", "Stereo", members[0].Address) { Members = members };
        var profiles = new[] { new { codec = "auto", transport = "auto", timing = "auto", sample_rate = 44100,
            selected_codec = "alac", selected_transport = "realtime", selected_timing = "ptp" } };
        var connection = new FakeConnection
        {
            ReceiverCapabilityResponse = new { @event = "receiver_capabilities", members = members.Select(member =>
                new { receiver_id = member.Id, host = System.Net.IPAddress.Parse(member.Address).ToString(), port = member.Port, known = true, profiles }).ToArray() },
            BeforeSend = (command, _) =>
            {
                if (command.Command == "hello") members[1] = members[1] with { Address = "192.0.2.99", Port = 7002 };
                return Task.CompletedTask;
            }
        };
        await using var controller = new SessionController(new FakeFactory(connection), new FakeAudio(),
            timing: Fast, sessionRecords: _ => { });
        await controller.StartAsync(group, Settings());
        await connection.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        foreach (var command in new[] { "get_receiver_capabilities", "start" })
        {
            var peers = connection.Commands.Single(c => c.Command == command).Parameters.GetProperty("peers");
            Assert.Equal(new[] { ("first", "192.0.2.8", 7000), ("second", "192.0.2.11", 7001) },
                peers.EnumerateArray().Select(peer => (peer.Text("receiver_id"), peer.Text("host"), peer.GetProperty("port").GetInt32())));
        }
    }
    [Fact]
    public async Task CapabilityCatalogRejectsUnspecifiedAddressBeforeProbing()
    {
        var connection = new FakeConnection { ReceiverCapabilityResponse = new { @event = "receiver_capabilities", members = Array.Empty<object>() } };
        var catalog = new ReceiverCapabilityCatalog(new FakeFactory(connection));
        await Assert.ThrowsAsync<IOException>(() => catalog.QueryAsync(Pod("test") with { Address = "0.0.0.0" }));
        Assert.DoesNotContain(connection.Commands, command => command.Command == "get_receiver_capabilities");
    }
    [Fact]
    public async Task SwitchingWaitsForPreviousCleanupAndRejectsStaleEvents()
    {
        var first = new FakeConnection(); var second = new FakeConnection(false); var factory = new FakeFactory(first, second); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        await controller.StartAsync(Pod("b"), Settings()); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1)); Assert.True(first.Disposed);
        second.Emit("error", session: first.Session, message: "stale"); second.Emit("streaming"); await Until(() => controller.Snapshot.State == PlaybackState.Streaming); Assert.Equal("b", controller.Snapshot.Receiver!.Id);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownDuringPairCleanupSkipsTheNextProcess(bool stereo)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeConnection { BlockDispose = release };
        var factory = new FakeFactory(first, new FakeConnection(), new FakeConnection());
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast, sessionRecords: _ => { });
        var receiver = stereo ? Pod() with { StereoId = "pair", Members = [Pod(), Pod("b") with { Address = "127.0.0.2" }] } : Pod();
        try
        {
            await controller.PairAsync(receiver, Settings(), (_, _) => Task.FromResult<string?>("1234"));
            await first.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            controller.BeginShutdown();
        }
        finally { release.TrySetResult(); }
        await Until(() => controller.Snapshot.State != PlaybackState.Pairing);
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
        Assert.Equal(1, factory.OpenCount);
    }
    [Fact]
    public async Task ShutdownDuringBackoffSkipsTheNextPlaybackProcess()
    {
        var first = new FakeConnection();
        var factory = new FakeFactory(first, new FakeConnection());
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast, sessionRecords: _ => { });
        var backoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<PlaybackState>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += state =>
        {
            if (state.State == PlaybackState.Connecting && state.Diagnostics?.LastFault is not null)
            {
                controller.BeginShutdown();
                backoff.TrySetResult();
            }
            if (backoff.Task.IsCompleted && state.State is PlaybackState.Idle or PlaybackState.Streaming)
                ended.TrySetResult(state.State);
        };
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "error", code = "clock_lost", retryable = true });
        await backoff.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PlaybackState.Idle, await ended.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, factory.OpenCount);
    }
    [Fact]
    public async Task ShutdownClosesAdmissionEvenWhenReplacementIsWaitingForCleanup()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeConnection { BlockDispose = release };
        var factory = new FakeFactory(first, new FakeConnection(), new FakeConnection());
        var limit = TimeSpan.FromSeconds(5);
        await using var controller = new SessionController(factory, new FakeAudio(),
            timing: Fast with { Read = limit }, sessionRecords: _ => { });
        Task replacement;
        try
        {
            await controller.StartAsync(Pod(), Settings());
            await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
            replacement = controller.StartAsync(Pod("next"), Settings());
            await first.Disposing.Task.WaitAsync(limit);
            controller.BeginShutdown();
        }
        finally { release.TrySetResult(); }
        await replacement.WaitAsync(limit);
        Assert.True(first.Disposed);
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
        await controller.PairAsync(Pod(), Settings(), (_, _) => throw new InvalidOperationException("Unexpected prompt."));
        Assert.False(await controller.TryStartAutomaticAsync(controller.CaptureAutomaticRequest(), Pod(), Settings()));
        await controller.StartAsync(Pod(), Settings());
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
        Assert.Equal(1, factory.OpenCount);
    }
    [Fact]
    public async Task SwitchDuringFailureWaitsForDispose()
    {
        var first = new FakeConnection { BlockDispose = new(TaskCreationOptions.RunContinuationsAsynchronously) }; var second = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        Task change;
        try
        {
            await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
            first.Emit("error", message: "peer disconnected"); await first.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(1));
            change = controller.StartAsync(Pod("b"), Settings()); Assert.False(second.Started.Task.IsCompleted);
        }
        finally { first.BlockDispose.TrySetResult(); }
        await change; await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1)); Assert.True(first.Disposed);
    }
    [Fact]
    public async Task ReconnectCleansOldProcessAndUsesFreshSession()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var audio = new FakeAudio(); await using var controller = new SessionController(new FakeFactory(first, second), audio, timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true; settings.MaxReconnectAttempts = 1;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming); first.Emit("error", message: "network lost");
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)); Assert.True(first.Disposed); Assert.NotEqual(first.Session, second.Session);
        Assert.Equal("manual", first.Commands.Single(c => c.Command == "start").Parameters.Text("intent"));
        Assert.Equal("automatic", second.Commands.Single(c => c.Command == "start").Parameters.Text("intent"));
        Assert.Null(first.Commands.Single(c => c.Command == "start").Parameters.Boolean("wait_for_release"));
        Assert.Null(second.Commands.Single(c => c.Command == "start").Parameters.Boolean("wait_for_release"));
    }
    [Theory]
    [InlineData("preempted")]
    [InlineData("ownership_unconfirmed")]
    public async Task OwnershipFaultRestoresSoundAndRequiresExplicitManualReconnect(string code)
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var factory = new FakeFactory(first, second); var audio = new FakeAudio();
        await using var controller = new SessionController(factory, audio, timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings, SessionStartIntent.Automatic);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal("automatic", first.Commands.Single(c => c.Command == "start").Parameters.Text("intent"));
        Assert.True(audio.Muted);
        first.EmitData(new { @event = "error", code, channel = "preemption", retryable = false, message = "ownership test" });
        await Until(() => first.Disposed && controller.RequiresManualReconnect);
        Assert.False(audio.Muted);
        Assert.Equal(code == "preempted" ? PlaybackState.Preempted : PlaybackState.Error, controller.Snapshot.State);
        await controller.StartAsync(Pod(), settings, SessionStartIntent.Automatic);
        settings.CustomBufferMs = 777; await controller.UpdateSettingsAsync(settings);
        await controller.RefreshReceiverAsync(Pod() with { Address = "127.0.0.2" }, controller.Snapshot, new Dictionary<string, string>());
        Assert.Equal(1, factory.OpenCount); Assert.True(controller.RequiresManualReconnect);
        await controller.StopAsync();
        await controller.StartAsync(Pod(), settings, SessionStartIntent.Automatic);
        Assert.Equal(1, factory.OpenCount);
        await controller.StartAsync(Pod(), settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.False(controller.RequiresManualReconnect); Assert.Equal(2, factory.OpenCount);
        Assert.Equal("manual", second.Commands.Single(c => c.Command == "start").Parameters.Text("intent"));
    }
    [Theory]
    [InlineData("preempted", false)]
    [InlineData("ownership_unconfirmed", true)]
    public async Task ReconnectRechecksAdmissionAfterCleanup(string code, bool stop)
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        var factory = new FakeFactory(first, second); var audio = new FakeAudio();
        await using var controller = new SessionController(factory, audio, timing: Fast, sessionRecords: _ => { });
        var receiver = Pod(); var settings = Settings();
        await controller.StartAsync(receiver, settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "error", code, channel = "preemption", retryable = false, message = "ownership test" });
        await Until(() => controller.RequiresManualReconnect && !controller.Snapshot.IsActive);
        var failed = controller.Snapshot;
        var intent = controller.CaptureAutomaticRequest().ExplicitIntent;
        var entered = audio.RestoreEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = audio.RestoreGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var eligible = true;
        Task<bool> reconnect;
        Task stopping = Task.CompletedTask;
        try
        {
            reconnect = controller.TryReconnectAsync(failed, intent, receiver, settings, () => Volatile.Read(ref eligible));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (stop) stopping = controller.StopAsync();
            else Volatile.Write(ref eligible, false);
        }
        finally { release.TrySetResult(); }
        Assert.False(await reconnect.WaitAsync(TimeSpan.FromSeconds(3)));
        await stopping.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, factory.OpenCount);
        Assert.True(controller.RequiresManualReconnect);
        Assert.False(await controller.TryReconnectAsync(failed, intent, receiver, settings, () => true));
        if (stop)
        {
            Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
            return;
        }
        Assert.Equal(failed.State, controller.Snapshot.State);
        Assert.Equal(failed.Message, controller.Snapshot.Message);
        Assert.Equal(failed.Receiver, controller.Snapshot.Receiver);
        Assert.True(await controller.TryReconnectAsync(controller.Snapshot, intent, receiver, settings, () => true));
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("manual", Assert.Single(second.Commands, c => c.Command == "start").Parameters.Text("intent"));
    }
    [Fact]
    public async Task ClockFaultLoopDoesNotReplenishRetriesFromStreamingUptime()
    {
        var processes = new[] { new FakeConnection(), new FakeConnection(), new FakeConnection() };
        var factory = new FakeFactory(processes); var clock = new AdaptiveLatencyTests.ManualClock();
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast, clock: clock);
        var settings = Settings(); settings.MaxReconnectAttempts = 2;
        await controller.StartAsync(Pod(), settings);
        for (var i = 0; i < 3; i++)
        {
            var process = processes[i];
            await Until(() => process.Started.Task.IsCompleted && controller.Snapshot.State == PlaybackState.Streaming);
            clock.Advance(20);
            process.EmitData(new { @event = "error", code = "clock_lost", retryable = true, message = "PTP stopped" });
            await process.DisposedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        await Until(() => controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal(3, factory.OpenCount); Assert.Equal(2, controller.Snapshot.Diagnostics!.ReconnectCount);
    }
    [Fact]
    public async Task AnEngineWithoutOwnershipProtectionCannotStartOrRetry()
    {
        var process = new FakeConnection { SupportsOwnershipGuard = false }; var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings);
        await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error);
        Assert.DoesNotContain(process.Commands, c => c.Command == "start");
        Assert.Equal(1, factory.OpenCount);
        Assert.Equal("ownership_guard_required", controller.Snapshot.Diagnostics?.LastFault?.Code);
    }
    [Fact]
    public async Task DesktopSessionRecordJoinsTheEngineRowAndCarriesTheWholeFaultStory()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var third = new FakeConnection();
        var records = new ConcurrentQueue<DesktopSessionRecord>();
        await using var controller = new SessionController(new FakeFactory(first, second, third), new FakeAudio(),
            timing: Fast, sessionRecords: records.Enqueue);
        var settings = Settings(); settings.ForceReconnect = true; settings.MaxReconnectAttempts = 2;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.Emit("error", message: "network lost");
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        second.Emit("error", message: "network lost");
        await third.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await controller.StopAsync();
        await Until(() => records.Count == 3);
        var rows = records.ToArray();
        // The join key is exactly the session id the engine receives on the wire;
        // the engine appends "-<session_epoch>" to it in session-summary.csv.
        Assert.Equal(first.Commands.Single(c => c.Command == "start").Session, rows[0].SessionId);
        Assert.Equal(first.Session, rows[0].SessionId);
        Assert.Equal(0, rows[0].DesktopReconnects);
        Assert.Equal(DesktopSessionLog.NoReconnect, rows[0].TransportFaultFirst);
        Assert.Equal(0, rows[0].TransportFaultCount);
        Assert.Equal(DesktopSessionLog.NoReconnect, rows[0].TransportFaultSeq);
        Assert.Equal(second.Commands.Single(c => c.Command == "start").Session, rows[1].SessionId);
        Assert.Equal(second.Session, rows[1].SessionId);
        Assert.Equal(1, rows[1].DesktopReconnects);
        // Reuses the existing reconnect path: the fault codes are its engine codes,
        // and they are already distinguishable from the engine's reset reasons.
        Assert.Equal("engine_error", rows[1].TransportFaultFirst);
        Assert.Equal(1, rows[1].TransportFaultCount);
        Assert.Equal("engine_error", rows[1].TransportFaultSeq);
        Assert.Equal(third.Commands.Single(c => c.Command == "start").Session, rows[2].SessionId);
        Assert.Equal(third.Session, rows[2].SessionId);
        Assert.Equal(2, rows[2].DesktopReconnects);
        Assert.Equal(2, rows[2].TransportFaultCount);
        Assert.Equal("engine_error;engine_error", rows[2].TransportFaultSeq);
        Assert.DoesNotContain("127.0.0.1", rows[1].SessionId + rows[1].TransportFaultSeq);
    }
    [Fact]
    public async Task AuthenticationFailureDoesNotReconnect()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true; await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.Emit("error", message: "authentication signature verification failed"); await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error); Assert.Equal(1, factory.OpenCount); Assert.Equal(PlaybackState.Error, controller.Snapshot.State);
    }
    [Fact]
    public async Task ConnectionTimeoutBecomesActionableError()
    {
        var process = new FakeConnection(false); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast with { Connect = TimeSpan.FromMilliseconds(60) });
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Error); Assert.Contains("timed out", controller.Snapshot.Message); await Until(() => process.Disposed);
    }
    [Fact]
    public async Task ApplyingEndpointAndLatencyRestartsOnceVolumeDoesNotRestart()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.CaptureMode = "endpoint"; settings.CaptureEndpoint = "device-id"; settings.LatencyMode = "buffered"; await controller.UpdateSettingsAsync(settings); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, factory.OpenCount); Assert.Equal("device-id", second.Commands.Single(c => c.Command == "start").Parameters.Text("capture_endpoint"));
        settings.MasterVolume = 20; await controller.UpdateSettingsAsync(settings); Assert.Equal(2, factory.OpenCount); Assert.Contains(second.Commands, c => c.Command == "set_gain" && c.Parameters.Number("gain") == .2);
    }
    [Fact]
    public async Task InactiveApplicationSelectionDoesNotRestartEndpointCapture()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.CaptureMode = "endpoint"; settings.CaptureEndpoint = "device-id";
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.CaptureApplicationPath = @"C:\Music.exe";
        settings.CaptureApplicationInstance = new(settings.CaptureApplicationPath, "Music", 41, 100);
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(1, factory.OpenCount); Assert.False(process.Disposed);
    }
    [Fact]
    public async Task StopAndFailedSessionRestoreMute()
    {
        var process = new FakeConnection(); var audio = new FakeAudio(); await using var controller = new SessionController(new FakeFactory(process), audio, timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => audio.Muted); process.Emit("error", message: "peer closed"); await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error); Assert.False(audio.Muted);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerDisposalFailureBlocksReplacementAndStopJoinsMuteRestoreBeforeRetry(bool originallyMuted)
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        var audio = new FakeAudio { Muted = originallyMuted };
        await using var controller = new SessionController(factory, audio, sessionRecords: _ => { });
        var settings = Settings(); settings.MuteWhileStreaming = true;
        var limit = TimeSpan.FromSeconds(5);
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupAtError = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += snapshot =>
        {
            if (snapshot.State == PlaybackState.Streaming) streaming.TrySetResult();
            if (snapshot.State == PlaybackState.Error) cleanupAtError.TrySetResult(controller.NeedsCleanup);
        };
        await controller.StartAsync(Pod(), settings);
        await streaming.Task.WaitAsync(limit);
        var entered = audio.RestoreEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = audio.RestoreGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0; var restoredBeforeRetry = false;
        process.BeforeDispose = () =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == 2) restoredBeforeRetry = audio.SavedMute is null && audio.Muted == originallyMuted;
            if (attempt <= 2) throw new EngineShutdownException(process, new IOException("Synthetic disposal failure"));
        };
        Task? stop = null;
        try
        {
            process.EmitData(new { @event = "error", code = "peer_closed", message = "Synthetic terminal fault", retryable = false });
            Assert.True(await cleanupAtError.Task.WaitAsync(limit));
            await entered.Task.WaitAsync(limit);
            Assert.Equal("engine_cleanup_failed", controller.Snapshot.Diagnostics?.LastFault?.Code);
            Assert.Equal(originallyMuted, audio.SavedMute);
            Assert.True(audio.Muted);
            Assert.False(await controller.TryStartAutomaticAsync(controller.CaptureAutomaticRequest(), Pod("b"), settings).WaitAsync(limit));
            await Assert.ThrowsAsync<EngineShutdownException>(() => controller.StopForRestartAsync().WaitAsync(limit));
            await Assert.ThrowsAsync<EngineShutdownException>(() => controller.StartAsync(Pod("b"), settings).WaitAsync(limit));
            await Assert.ThrowsAsync<EngineShutdownException>(() => controller.PairAsync(Pod("b"), settings, (_, _) => Task.FromResult<string?>(null)).WaitAsync(limit));
            Assert.Equal("a", controller.Snapshot.Receiver?.Id);

            stop = controller.StopAsync();
            Assert.False(stop.IsCompleted);
            Assert.Equal(1, attempts);
            release.TrySetResult();
            await Assert.ThrowsAsync<EngineShutdownException>(() => stop.WaitAsync(limit));
            stop = null;
            Assert.Equal(2, attempts);
            Assert.True(restoredBeforeRetry);
            Assert.True(controller.NeedsCleanup);
            Assert.False(process.Disposed);

            await controller.StopAsync().WaitAsync(limit);
            Assert.Equal(3, attempts);
            Assert.True(process.Disposed);
            Assert.False(controller.NeedsCleanup);
            Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
            Assert.Equal(originallyMuted, audio.Muted);
            Assert.Equal(1, factory.OpenCount);
        }
        finally
        {
            release.TrySetResult();
            process.BeforeDispose = null;
            try { await (stop ?? controller.StopAsync()).WaitAsync(limit); }
            catch (EngineShutdownException) { await controller.StopAsync().WaitAsync(limit); }
        }
    }
    [Fact]
    public async Task ReplacementPublishesCleanupFailureWhenCancelledPairDisposalFails()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pair = new FakeConnection { BlockDispose = release };
        var factory = new FakeFactory(pair);
        await using var controller = new SessionController(factory, new FakeAudio(), sessionRecords: _ => { });
        var limit = TimeSpan.FromSeconds(5);
        var attempts = 0;
        pair.BeforeDispose = () =>
        {
            if (++attempts == 1) throw new EngineShutdownException(pair, new IOException("Synthetic disposal failure"));
        };
        Task replacement;
        try
        {
            await controller.PairAsync(Pod(), Settings(), (_, _) => Task.FromResult<string?>(null));
            await pair.Disposing.Task.WaitAsync(limit);
            Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
            replacement = controller.StartAsync(Pod("b"), Settings());
            Assert.False(replacement.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<EngineShutdownException>(() => replacement.WaitAsync(limit));
        Assert.True(controller.NeedsCleanup);
        Assert.Equal(PlaybackState.Error, controller.Snapshot.State);
        Assert.Equal("engine_cleanup_failed", controller.Snapshot.Diagnostics?.LastFault?.Code);
        Assert.Equal("a", controller.Snapshot.Receiver?.Id);
        Assert.Equal(1, factory.OpenCount);
        await controller.StopAsync().WaitAsync(limit);
        Assert.Equal(2, attempts);
        Assert.False(controller.NeedsCleanup);
    }
    [Fact]
    public async Task StopSurfacesANewDisposalFailureBeforeRetryingOnTheNextStop()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), sessionRecords: _ => { });
        var limit = TimeSpan.FromSeconds(5);
        await controller.StartAsync(Pod(), Settings());
        await process.Started.Task.WaitAsync(limit);
        var attempts = 0;
        process.BeforeDispose = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new EngineShutdownException(process, new IOException("Synthetic disposal failure"));
        };
        await Assert.ThrowsAsync<EngineShutdownException>(() => controller.StopAsync().WaitAsync(limit));
        Assert.True(controller.NeedsCleanup);
        Assert.Equal(1, attempts);
        await controller.StopAsync().WaitAsync(limit);
        Assert.Equal(2, attempts);
        Assert.True(process.Disposed);
        Assert.False(controller.NeedsCleanup);
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
    }
    [Fact]
    public async Task TurningOffMuteWhileStreamingRestoresImmediately()
    {
        var process = new FakeConnection(); var audio = new FakeAudio(); await using var controller = new SessionController(new FakeFactory(process), audio, timing: Fast);
        var settings = Settings(); await controller.StartAsync(Pod(), settings); await Until(() => audio.Muted); settings.MuteWhileStreaming = false; await controller.UpdateSettingsAsync(settings); Assert.False(audio.Muted);
    }
    [Fact]
    public async Task SettingsAppliedDuringStandbyCleanupCannotMuteLocalOutputAgain()
    {
        var process = new FakeConnection(); var audio = new FakeAudio();
        await using var controller = new SessionController(new FakeFactory(process), audio, timing: Fast);
        var settings = Settings(); settings.StandbyEnabled = true;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var calls = audio.MuteCalls;
        audio.RestoreEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.RestoreGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            process.EmitData(new { @event = "standby", reason = "silence" });
            await audio.RestoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
            // Cleanup has changed the audio state but has not yet published Standby.
            Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
            settings.MasterVolume = 25;
            var edit = controller.UpdateSettingsAsync(settings);
            Assert.Equal(calls, audio.MuteCalls);
            audio.RestoreGate.TrySetResult(); await edit;
            await Until(() => controller.Snapshot.State == PlaybackState.Standby);
            Assert.False(audio.Muted); Assert.Equal(calls, audio.MuteCalls);
        }
        finally { audio.RestoreGate.TrySetResult(); }
    }
    [Fact]
    public async Task StandbyEditsApplyToResumedSessionAndFailureRestoresLocalMute()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); var audio = new FakeAudio();
        await using var controller = new SessionController(factory, audio, timing: Fast);
        var settings = Settings(); settings.StandbyEnabled = true;
        await controller.StartAsync(Pod(), settings); await Until(() => audio.Muted);
        process.EmitData(new { @event = "standby", reason = "silence" });
        await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        Assert.False(audio.Muted);
        settings.MasterVolume = 0; settings.Equalizer = Sound(4); settings.StandbySilenceSeconds = 20;
        await controller.UpdateSettingsAsync(settings);
        Assert.Equal(1, factory.OpenCount); Assert.False(audio.Muted);
        Assert.Equal(0, process.Commands.Last(c => c.Command == "set_gain").Parameters.Number("gain"));
        Assert.Equal(4, EqGain(process.Commands.Last(c => c.Command == "set_equalizer")));
        Assert.Equal(20, process.Commands.Last(c => c.Command == "set_standby").Parameters.Number("silence_seconds"));
        process.Emit("resuming"); process.Emit("streaming");
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.True(audio.Muted); Assert.Equal(1, factory.OpenCount);
        process.Emit("error", message: "resume connection failed");
        await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error);
        Assert.False(audio.Muted);
    }
    [Fact]
    public async Task EngineStandbyReleasesMuteAndMetricsCannotOverrideState()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.StandbyEnabled = true; settings.StandbySilenceSeconds = 5;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "standby", reason = "silence" });
        process.Emit("capture_metrics", metrics: new { last_audio_qpc_ns = 1, capture_to_send_p95_ms = (double?)null, underrun_packets = 2 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 2);
        Assert.Equal(PlaybackState.Standby, controller.Snapshot.State); Assert.Equal(1, factory.OpenCount); Assert.Null(controller.Snapshot.Metrics!.CaptureToSendP95);
    }
    [Fact]
    public async Task ApplicationCaptureNeverMutesEndpointAndLiveStandbyEditsDoNotRestart()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); var audio = new FakeAudio();
        await using var controller = new SessionController(factory, audio, timing: Fast);
        var settings = Settings(); settings.CaptureMode = "application"; settings.CaptureApplicationPath = @"C:\Player.exe";
        settings.CaptureApplicationInstance = new(settings.CaptureApplicationPath, "Player", 42, 123);
        settings.StandbyEnabled = true; settings.Options("a").StandbySeconds = 7;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.False(audio.Muted);
        var start = process.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal("application", start.Text("source")); Assert.Equal(42, start.Integer("capture_process_id"));
        Assert.Equal(123, start.Integer("capture_process_started_at")); Assert.Equal(JsonValueKind.Null, start.GetProperty("capture_endpoint").ValueKind);
        Assert.Equal(7, start.GetProperty("standby").Number("silence_seconds"));
        process.EmitData(new { @event = "standby", reason = "silence" }); await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        settings.Options("a").StandbySeconds = 20; await controller.UpdateSettingsAsync(settings);
        Assert.Equal(20, process.Commands.Last(c => c.Command == "set_standby").Parameters.Number("silence_seconds"));
        Assert.Equal(1, factory.OpenCount); Assert.False(audio.Muted);
        process.Emit("resuming"); await Until(() => controller.Snapshot.State == PlaybackState.Connecting);
        process.Emit("streaming"); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.False(audio.Muted); Assert.Equal(1, factory.OpenCount);
        await controller.StopAsync(); process.Emit("streaming"); Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
    }
    [Fact]
    public async Task ApplicationCanWaitBeforeFirstConnectionWithoutFallbackAndStopCancelsWaiting()
    {
        var process = new FakeConnection(false); var factory = new FakeFactory(process); var audio = new FakeAudio();
        await using var controller = new SessionController(factory, audio, timing: Fast);
        var settings = Settings(); settings.CaptureMode = "application"; settings.CaptureApplicationPath = @"C:\Missing.exe";
        await controller.StartAsync(Pod(), settings); await process.Started.Task;
        process.EmitData(new { @event = "standby", reason = "application_unavailable" });
        await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        process.Emit("capture_metrics", metrics: new { last_audio_qpc_ns = long.MaxValue });
        await Until(() => controller.Snapshot.Metrics is not null);
        Assert.Equal(PlaybackState.Standby, controller.Snapshot.State); Assert.False(audio.Muted);
        await controller.StopAsync(); Assert.True(process.Disposed); Assert.Equal(1, factory.OpenCount);
    }
    [Fact]
    public async Task StandbyEditsDuringHelloWaitForStartAndKeepLatestPolicy()
    {
        var process = new FakeConnection { RespondHello = false }; var settings = Settings();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), settings);
        await Until(() => process.Commands.Any(c => c.Command == "hello"));
        settings.StandbyEnabled = true; settings.StandbySilenceSeconds = 20;
        await controller.UpdateSettingsAsync(settings);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_standby");
        process.EmitHello(); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var commands = process.Commands.ToArray();
        Assert.True(Array.FindIndex(commands, c => c.Command == "start") < Array.FindIndex(commands, c => c.Command == "set_standby"));
        var policy = commands.Last(c => c.Command == "set_standby").Parameters;
        Assert.True(policy.Boolean("enabled")); Assert.Equal(20, policy.Number("silence_seconds"));
    }
    [Fact]
    public async Task IncompleteStereoGroupNeverStartsEngine()
    {
        var factory = new FakeFactory(); await using var controller = new SessionController(factory, new FakeAudio());
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync(Pod() with { StereoId = "pair", Members = [Pod()] }, Settings())); Assert.Equal(0, factory.OpenCount);
    }
    [Fact]
    public async Task PairCancellationDoesNotStartPlayback()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.PairAsync(Pod(), Settings(), (_, _) => Task.FromResult<string?>(null)); await Until(() => process.Disposed);
        Assert.Equal(PlaybackState.Idle, controller.Snapshot.State); Assert.DoesNotContain(process.Commands, c => c.Command == "start");
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PairPinDeadlineAndLifetimeStopHaveDistinctTerminalStatesWithoutPlayback(bool expirePin)
    {
        var limit = TimeSpan.FromSeconds(10);
        var releaseDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new FakeConnection { BlockDispose = releaseDispose };
        var factory = new FakeFactory(process); var audio = new FakeAudio();
        var timing = SessionTiming.Default with { Pin = expirePin ? TimeSpan.FromMilliseconds(100) : Timeout.InfiniteTimeSpan };
        await using var controller = new SessionController(factory, audio, timing: timing);
        var pinEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pinCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pinAnswer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource<SessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new ConcurrentQueue<PlaybackState>();
        controller.Changed += snapshot =>
        {
            states.Enqueue(snapshot.State);
            if (snapshot.State == PlaybackState.Error) failure.TrySetResult(snapshot);
        };
        Task? stop = null;
        CancellationTokenRegistration pinRegistration = default;
        try
        {
            await controller.PairAsync(Pod(), Settings(), async (_, token) =>
            {
                // WaitAsync's cancellation callback may unwind this delegate before
                // an earlier registration runs. Keep the observation registered
                // until the outer finally has joined the pairing attempt.
                pinRegistration = token.Register(() => pinCancelled.TrySetResult());
                pinEntered.TrySetResult(token);
                return await pinAnswer.Task.WaitAsync(token);
            });
            await process.PairSent.Task.WaitAsync(limit);
            var pinToken = await pinEntered.Task.WaitAsync(limit);
            if (!expirePin) stop = controller.StopAsync();
            await pinCancelled.Task.WaitAsync(limit);
            await process.StopSent.Task.WaitAsync(limit);
            await process.Disposing.Task.WaitAsync(limit);
            Assert.True(pinToken.IsCancellationRequested);
            Assert.False(process.DisposedSignal.Task.IsCompleted);
            Assert.False(failure.Task.IsCompleted);
            Assert.DoesNotContain(process.Commands, command => command.Command is "pair_pin" or "start");

            releaseDispose.TrySetResult();
            await process.DisposedSignal.Task.WaitAsync(limit);
            if (expirePin)
            {
                var failed = await failure.Task.WaitAsync(limit);
                Assert.Equal(PlaybackState.Error, failed.State);
                Assert.False(string.IsNullOrWhiteSpace(failed.Message));
                Assert.Equal(PlaybackState.Error, controller.Snapshot.State);
                // Join the completed pairing attempt before checking that no later
                // continuation can send a PIN or advance into playback.
                await controller.StopAsync().WaitAsync(limit);
            }
            else
            {
                await stop!.WaitAsync(limit);
                Assert.Equal(PlaybackState.Idle, controller.Snapshot.State);
                Assert.False(failure.Task.IsCompleted);
            }
            Assert.True(process.Disposed);
            Assert.Equal(1, factory.OpenCount);
            Assert.Single(process.Commands, command => command.Command == "pair");
            Assert.Contains(process.Commands, command => command.Command == "stop");
            Assert.DoesNotContain(process.Commands, command => command.Command is "pair_pin" or "start");
            Assert.DoesNotContain(PlaybackState.Streaming, states);
            Assert.False(audio.Muted);
        }
        finally
        {
            pinAnswer.TrySetResult(null);
            releaseDispose.TrySetResult();
            try
            {
                await controller.StopAsync().WaitAsync(limit);
                if (stop is not null) await stop.WaitAsync(limit);
            }
            finally { pinRegistration.Dispose(); }
        }
    }
    [Fact]
    public async Task PairBothMembersThenStartOneStereoSession()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var stream = new FakeConnection(); var factory = new FakeFactory(first, second, stream); await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var group = Pod() with { StereoId = "pair", Members = [Pod(), Pod("b") with { Address = "127.0.0.2" }] };
        await controller.PairAsync(group, Settings(), (_, _) => Task.FromResult<string?>("1234")); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(3, factory.OpenCount); Assert.True(first.Disposed); Assert.True(second.Disposed); Assert.Equal(2, stream.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers").GetArrayLength());
    }
    [Fact]
    public async Task InfoRetryIsLoggedWithoutLeavingAWarningAfterStreamingStarts()
    {
        var process = new FakeConnection(false);
        var log = new ConcurrentQueue<string>();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), log.Enqueue, timing: Fast);
        await controller.StartAsync(Pod(), Settings());
        await process.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        process.EmitData(new
        {
            @event = "warning", code = "member_setup_retry", channel = "setup", phase = "info",
            message = "GET /info: control read timeout", attempt = 1, read_timeout_ms = 4000,
            retry_read_timeout_ms = 8000, recovered = false
        });
        process.Emit("streaming");
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var retry = Assert.Single(log, line => line.Contains("member_setup_retry"));
        Assert.Contains("GET /info: control read timeout", retry);
        Assert.Contains("retry_read_timeout_ms", retry);
        Assert.Empty(controller.Snapshot.Diagnostics!.Warnings!);
        Assert.Null(controller.Snapshot.CurrentFault);
    }
    [Fact]
    public async Task RecoverableWarningsAndTransportMetricsDoNotRestartOrUnmute()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); var audio = new FakeAudio();
        await using var controller = new SessionController(factory, audio, timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.Emit("capture_metrics", metrics: new { underrun_packets = 2, input_rate = 48000 });
        process.EmitData(new { @event = "warning", code = "feedback_delayed", host = "a", channel = "feedback", message = "slow", recovered = false });
        process.EmitData(new { @event = "warning", code = "media_send_delayed", host = "b", channel = "media", message = "busy", recovered = false });
        process.EmitData(new { @event = "transport_metrics", session_uptime_ms = 1234, sender_late_recoveries = 3, members = new object[] { new { host = "a", media = new { retransmits_sent = 4 }, health = new { feedback_delayed = true, feedback_rtt_ms = 42 } }, new { host = "b" } } });
        await Until(() => controller.Snapshot.Diagnostics?.Transport is not null);
        Assert.Equal(1, factory.OpenCount); Assert.True(audio.Muted); Assert.Equal(PlaybackState.Streaming, controller.Snapshot.State);
        Assert.Equal(2, controller.Snapshot.Metrics!.Underruns); Assert.Null(controller.Snapshot.Metrics.DroppedFrames);
        Assert.Equal(2, controller.Snapshot.Diagnostics!.Warnings!.Count);
        var transport = controller.Snapshot.Diagnostics.Transport!; Assert.Equal(3, transport.SenderLateRecoveries); Assert.Equal(4, transport.Members[0].RetransmitsSent); Assert.Null(transport.Members[1].RetransmitsSent);
        process.EmitData(new { @event = "warning", code = "feedback_recovered", host = "a", channel = "feedback", message = "ok", recovered = true });
        await Until(() => controller.Snapshot.Diagnostics?.Warnings?.Count == 1);
        Assert.Equal("b", controller.Snapshot.Diagnostics!.Warnings![0].Host); Assert.True(audio.Muted);
    }
    [Fact]
    public async Task ClockRecoveryWarningClearsTheOriginalFault()
    {
        var process = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings());
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        process.EmitData(new
        {
            @event = "warning", channel = "clock", code = "recovery_original_fault",
            host = "a", fault_code = "clock_lost", recovered = false, message = "PTP stopped"
        });
        await Until(() => controller.Snapshot.Diagnostics?.Warnings?.Count == 1);

        process.EmitData(new
        {
            @event = "warning", channel = "clock", code = "recovery_original_fault",
            host = "a", fault_code = "clock_lost", recovered = true, message = "PTP resumed"
        });
        await Until(() => controller.Snapshot.Diagnostics?.Warnings?.Count == 0);
        Assert.Empty(controller.Snapshot.Diagnostics!.Warnings ?? []);
    }
    [Fact]
    public async Task ReconnectRetainsFailureAndMetricsUntilANewPlayback()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var third = new FakeConnection(); var factory = new FakeFactory(first, second, third);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.Emit("capture_metrics", metrics: new { underrun_packets = 7, dropped_frames = 11 });
        first.EmitData(new { @event = "transport_metrics", sender_late_recoveries = 2, members = new[] { new { host = "a", media = new { retransmits_sent = 5 } } } });
        await Until(() => controller.Snapshot.Diagnostics?.Transport is not null);
        first.EmitData(new { @event = "error", code = "peer_closed", host = "a", channel = "events", message = "connection ended", retryable = true });
        await Until(() => factory.OpenCount == 2 && controller.Snapshot.State == PlaybackState.Streaming);
        var diagnostics = controller.Snapshot.Diagnostics!;
        Assert.Equal(1, diagnostics.ReconnectCount); Assert.Equal("peer_closed", diagnostics.LastFault!.Code);
        Assert.Equal(7, diagnostics.CaptureBeforeFault!.Underruns); Assert.Equal(2, diagnostics.TransportBeforeFault!.SenderLateRecoveries);
        Assert.Null(controller.Snapshot.Metrics); Assert.Null(diagnostics.Transport);
        second.EmitData(new { @event = "transport_metrics", sender_late_recoveries = 0, members = Array.Empty<object>() });
        await Until(() => controller.Snapshot.Diagnostics?.Transport is not null); Assert.Equal(2, controller.Snapshot.Diagnostics!.TransportBeforeFault!.SenderLateRecoveries);
        await controller.StartAsync(Pod("new"), settings); await Until(() => factory.OpenCount == 3 && controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal(0, controller.Snapshot.Diagnostics!.ReconnectCount); Assert.Null(controller.Snapshot.Diagnostics.LastFault);
    }
    [Fact]
    public async Task RetryDetailsSurviveBackoffAndMetricsButExpireWhenPlaybackRecovers()
    {
        var first = new FakeConnection(false);
        var second = new FakeConnection(false);
        var factory = new FakeFactory(first, second);
        var timeout = TimeSpan.FromSeconds(5);
        await using var controller = new SessionController(factory, new FakeAudio(),
            timing: Fast with { Connect = timeout, Read = timeout }, sessionRecords: _ => { });
        var backoff = new TaskCompletionSource<SessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += snapshot =>
        {
            if (snapshot.State == PlaybackState.Connecting && snapshot.Diagnostics?.LastFault is not null && factory.OpenCount == 1)
                backoff.TrySetResult(snapshot);
        };
        await controller.StartAsync(Pod(), Settings());
        await first.Started.Task.WaitAsync(timeout);
        first.Emit("streaming");
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "error", code = "clock_lost", channel = "clock", message = "Synthetic clock failure", retryable = true });
        var waiting = await backoff.Task.WaitAsync(timeout);
        var fault = Assert.IsType<EngineNotice>(waiting.Diagnostics?.LastFault);
        Assert.Equal(fault.Detail, ErrorDetailsText.For(waiting, ""));

        await second.Started.Task.WaitAsync(timeout);
        var status = controller.Snapshot.Message;
        Assert.Equal(fault.Detail, ErrorDetailsText.For(controller.Snapshot, ""));
        second.Emit("resuming");
        second.Emit("capture_metrics", metrics: new { underrun_packets = 7 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 7);
        Assert.Equal(status, controller.Snapshot.Message);
        Assert.Equal(fault.Detail, ErrorDetailsText.For(controller.Snapshot, ""));

        second.Emit("streaming");
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Empty(ErrorDetailsText.For(controller.Snapshot, ""));
        second.Emit("standby");
        await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        second.Emit("resuming");
        await Until(() => controller.Snapshot.State == PlaybackState.Connecting);
        Assert.Equal(L.Get("Audio detected; reconnecting…"), controller.Snapshot.Message);
        Assert.Equal(fault, controller.Snapshot.Diagnostics?.LastFault);
        Assert.Empty(ErrorDetailsText.For(controller.Snapshot, ""));
    }
    [Fact]
    public async Task FirstAudioAfterWaitingIsAnInitialConnection()
    {
        var first = new FakeConnection(false);
        await using var controller = new SessionController(new FakeFactory(first), new FakeAudio(), timing: Fast, sessionRecords: _ => { });
        await controller.StartAsync(Pod(), Settings());
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        first.Emit("standby");
        await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        first.Emit("resuming");
        await Until(() => controller.Snapshot.State == PlaybackState.Connecting);
        Assert.Equal(L.Get("Connecting…"), controller.Snapshot.Message);
    }
    [Fact]
    public async Task StructuredNonretryableFaultDoesNotDependOnMessageText()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process);
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        var settings = Settings(); settings.ForceReconnect = true;
        await controller.StartAsync(Pod(), settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "error", code = "protocol_error", host = "a", channel = "feedback", message = "invalid reply", retryable = false });
        await Until(() => process.Disposed && controller.Snapshot.State == PlaybackState.Error);
        Assert.Equal(1, factory.OpenCount); Assert.Equal("feedback", controller.Snapshot.Diagnostics!.LastFault!.Channel);
    }
    [Fact]
    public async Task StaleTransportAndWarningsCannotModifyNewPlayback()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        await controller.StartAsync(Pod("new"), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        second.EmitData(new { @event = "warning", host = "old", channel = "events", message = "stale" }, first.Session);
        second.EmitData(new { @event = "transport_metrics", sender_late_recoveries = 99 }, first.Session);
        second.Emit("capture_metrics", metrics: new { underrun_packets = 1 });
        await Until(() => controller.Snapshot.Metrics?.Underruns == 1);
        Assert.Null(controller.Snapshot.Diagnostics!.Transport); Assert.Empty(controller.Snapshot.Diagnostics.Warnings ?? []);
    }
    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)); while (!predicate()) await Task.Delay(5, timeout.Token);
    }
    [Fact]
    public async Task DeviceVolumeReadsWithoutWritingAndDebouncesLatestTarget()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: SessionTiming.Default);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Null(controller.Snapshot.DeviceVolume!.Actual);
        await controller.SetDeviceVolumeAsync("a", 90);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_device_volume");
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 28, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 28);
        Assert.DoesNotContain(process.Commands, c => c.Command == "set_device_volume");
        var first = controller.SetDeviceVolumeAsync("a", 40);
        var last = controller.SetDeviceVolumeAsync("a", 55);
        await Until(() => process.Commands.Any(c => c.Command == "set_device_volume"));
        var command = Assert.Single(process.Commands, c => c.Command == "set_device_volume");
        Assert.Equal(55, command.Parameters.Number("volume"));
        var sequence = command.Parameters.Integer("sequence");
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 28, sequence, status = "pending", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.ReadAfterWrite == true);
        Assert.Equal(55, controller.Snapshot.DeviceVolume!.Display);
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 55, sequence, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Target is null);
        Assert.Equal(55, controller.Snapshot.DeviceVolume!.Actual);
        await controller.StopAsync(); await Task.WhenAll(first, last);
        Assert.Null(controller.Snapshot.DeviceVolume!.Actual);
    }
    [Fact]
    public async Task StereoLeaderIsFirstAndOnlyLeaderReadoutIsAccepted()
    {
        var process = new FakeConnection(); await using var controller = new SessionController(new FakeFactory(process), new FakeAudio(), timing: Fast);
        var leader = new Receiver("leader", "leader", "127.0.0.2") { IsLeader = true };
        var group = Pod("stereo:pair") with { Members = [Pod(), leader] };
        await controller.StartAsync(group, Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        Assert.Equal("127.0.0.2", process.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].Text("host"));
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 90, sequence = 0, status = "confirmed", available = true });
        process.EmitData(new { @event = "device_volume", host = "127.0.0.2", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 30);
    }
    [Fact]
    public async Task ReconnectDiscardsOldVolumeAndPendingEdits()
    {
        var first = new FakeConnection(); var second = new FakeConnection();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        await controller.StartAsync(Pod(), Settings()); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        first.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 30);
        var edit = controller.SetDeviceVolumeAsync("a", 80);
        await controller.StartAsync(Pod(), Settings()); await Until(() => second.Session.Length > 0 && controller.Snapshot.State == PlaybackState.Streaming);
        await edit; Assert.Null(controller.Snapshot.DeviceVolume!.Actual);
        second.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 80, sequence = 0, status = "confirmed", available = true }, first.Session);
        second.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 32, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.DeviceVolume?.Actual == 32);
        Assert.DoesNotContain(second.Commands, c => c.Command == "set_device_volume");
    }
    private static (Receiver Receiver, AppSettings Settings) SoftwareGroup()
    {
        var settings = Settings(); settings.SoftwareGroups.Add(new() { Id = "software:test", LeftId = "a", RightId = "b", LeftOffsetMs = -80, RightOffsetMs = 25 });
        settings.Options("a").Codec = "alac"; settings.Options("a").Transport = "buffered"; settings.Options("b").Codec = "pcm"; settings.Options("b").Timing = "ntp";
        return (SoftwareStereo.Resolve([Pod("a"), Pod("b") with { Address = "127.0.0.2" }], settings).Single(), settings);
    }
    [Fact]
    public async Task ApplicationStandbyKeepsSoftwareGroupProfilesAndMemberVolumeRouting()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); var audio = new FakeAudio();
        var (receiver, settings) = SoftwareGroup();
        settings.CaptureMode = "application"; settings.CaptureApplicationPath = @"C:\Player.exe";
        settings.SoftwareGroups[0].SampleRate = "48000"; settings.StandbyEnabled = true;
        await using var controller = new SessionController(factory, audio, timing: Fast);
        await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var start = process.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal("application", start.Text("source")); Assert.Equal("software_stereo", start.Text("group_mode"));
        Assert.Equal(48000, start.Number("sample_rate")); Assert.Equal(2, start.GetProperty("peers").GetArrayLength());
        Assert.Equal("buffered", start.GetProperty("peers")[0].GetProperty("profile").Text("transport"));
        Assert.Equal("right", start.GetProperty("peers")[1].GetProperty("profile").Text("channel"));
        process.EmitData(new { @event = "device_volume", host = "127.0.0.2", volume = 30, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.MemberVolumes?.ContainsKey("b") == true);
        process.EmitData(new { @event = "standby", reason = "silence" }); await Until(() => controller.Snapshot.State == PlaybackState.Standby);
        var edit = controller.SetDeviceVolumeAsync("b", 45);
        await Until(() => process.Commands.Any(c => c.Command == "set_device_volume"));
        var volume = process.Commands.Single(c => c.Command == "set_device_volume").Parameters;
        Assert.Equal("127.0.0.2", volume.Text("host"));
        settings.MasterVolume = 0; settings.StandbySilenceSeconds = 20;
        await controller.UpdateSettingsAsync(settings);
        process.Emit("resuming"); process.Emit("streaming"); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "device_volume", host = "127.0.0.2", volume = 45, sequence = volume.Integer("sequence"), status = "confirmed", available = true });
        await Until(() => controller.Snapshot.MemberVolumes?["b"].Actual == 45);
        Assert.Equal(1, factory.OpenCount); Assert.Equal(0, audio.MuteCalls);
        await controller.StopAsync(); await edit;
    }
    [Fact]
    public async Task SoftwareGroupSerializesMemberProfilesAndReconnectsTogetherWithoutGlobalForceReconnect()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second); var (receiver, settings) = SoftwareGroup();
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast); await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        var start = first.Commands.Single(c => c.Command == "start").Parameters; Assert.Equal("software_stereo", start.Text("group_mode")); Assert.Equal(2, start.GetProperty("peers").GetArrayLength());
        Assert.Equal("left", start.GetProperty("peers")[0].GetProperty("profile").Text("channel")); Assert.Equal("buffered", start.GetProperty("peers")[0].GetProperty("profile").Text("transport"));
        Assert.Equal("right", start.GetProperty("peers")[1].GetProperty("profile").Text("channel")); Assert.Equal("pcm", start.GetProperty("peers")[1].GetProperty("profile").Text("codec"));
        first.EmitData(new { @event = "error", host = "127.0.0.2", channel = "events", code = "peer_closed", retryable = true, message = "member disconnected" }); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(first.Disposed); Assert.Equal(2, second.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers").GetArrayLength()); Assert.DoesNotContain(first.Commands, c => c.Command == "set_device_volume");
    }
    [Fact]
    public async Task MultiRoomGroupSerializesAllMembersAndStartsMultiRoomStreaming()
    {
        var first = new FakeConnection(); var factory = new FakeFactory(first);
        var settings = Settings();
        var group = new SoftwareStereoGroup
        {
            Id = "software:multi",
            Name = "Whole Home",
            GroupMode = "multi_room",
            Members = [
                new() { ReceiverId = "a", OffsetMs = 0 },
                new() { ReceiverId = "b", OffsetMs = -20 },
                new() { ReceiverId = "c", OffsetMs = 35 }
            ]
        };
        settings.SoftwareGroups.Add(group);
        var catalog = new[] { Pod("a"), Pod("b") with { Address = "127.0.0.2" }, Pod("c") with { Address = "127.0.0.3" } };
        var receiver = SoftwareStereo.Resolve(catalog, settings).Single();
        Assert.True(receiver.Complete && receiver.Online);
        Assert.Equal("Multi-room · 3 speakers", receiver.Detail);

        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);

        var start = first.Commands.Single(c => c.Command == "start").Parameters;
        Assert.Equal("multi_room", start.Text("group_mode"));
        Assert.Equal(3, start.GetProperty("peers").GetArrayLength());
        for (var i = 0; i < 3; i++)
            Assert.Equal("stereo", start.GetProperty("peers")[i].GetProperty("profile").Text("channel"));
        Assert.Equal(0, start.GetProperty("peers")[0].GetProperty("profile").Integer("sync_offset_ms"));
        Assert.Equal(-20, start.GetProperty("peers")[1].GetProperty("profile").Integer("sync_offset_ms"));
        Assert.Equal(35, start.GetProperty("peers")[2].GetProperty("profile").Integer("sync_offset_ms"));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiRoomStartAndReconnectUseTheHomeTheaterSettings(bool forceLatency)
    {
        var connection = new FakeConnection { SupportsInitialVolume = true };
        var retry = new FakeConnection { SupportsInitialVolume = true };
        var settings = Settings();
        settings.LatencyMode = LatencyPolicy.Mode;
        settings.ForceReconnect = true;
        var theater = settings.Options("stereo:home");
        theater.LastVolume = 100;
        theater.LatencyMode = "custom";
        theater.CustomBufferMs = 375;
        theater.ForceLatency = forceLatency;
        settings.Options("a").LastVolume = 20;
        settings.Options("b").LatencyMode = "buffered";
        var left = Pod("a") with { StereoId = "home", IsLeader = true };
        var right = Pod("b") with { StereoId = "home", Address = "127.0.0.2" };
        var native = left with { Id = "stereo:home", Members = [left, right] };
        var other = Pod("c") with { Address = "127.0.0.3", Model = "AirPort Express" };
        if (forceLatency)
        {
            var airport = settings.Options(other.Id);
            airport.LatencyMode = "custom";
            airport.CustomBufferMs = 375;
            airport.ForceLatency = true;
        }
        settings.SoftwareGroups.Add(new() { GroupMode = "multi_room", Members = [
            new() { ReceiverId = native.Id, OffsetMs = -20 }, new() { ReceiverId = other.Id }
        ] });
        var receiver = SoftwareStereo.Resolve([native, other], settings).Single();
        await using var controller = new SessionController(new FakeFactory(connection, retry), new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        CheckStart(connection);
        connection.EmitData(new { @event = "error", host = "127.0.0.2", channel = "events", code = "peer_closed", retryable = true, message = "member disconnected" });
        await retry.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        CheckStart(retry);

        if (forceLatency)
        {
            var conflicting = settings.Clone();
            conflicting.Options(other.Id).CustomBufferMs = 425;
            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync(receiver, conflicting));
        }

        void CheckStart(FakeConnection attempt)
        {
            var start = attempt.Commands.Single(c => c.Command == "start").Parameters;
            Assert.Equal(forceLatency, start.TryGetProperty("force_latency", out _));
            Assert.False(start.TryGetProperty("adaptive_latency", out _));
            Assert.Equal(375, start.Integer("latency_ms"));
            var peers = start.GetProperty("peers").EnumerateArray().ToDictionary(p => p.Text("receiver_id"));
            Assert.Equal(3, peers.Count);
            foreach (var id in new[] { "a", "b" })
            {
                Assert.Equal(100, peers[id].Integer("volume"));
                Assert.Equal("home", peers[id].Text("group_id"));
                var profile = peers[id].GetProperty("profile");
                Assert.Equal(-20, profile.Integer("sync_offset_ms"));
                Assert.Equal(375, profile.Integer("latency_ms"));
            }
            Assert.False(peers[other.Id].TryGetProperty("group_id", out _));
            Assert.Equal(forceLatency ? 375 : 50, peers[other.Id].GetProperty("profile").Integer("latency_ms"));
        }
    }
    [Fact]
    public async Task MultiRoomPairVolumeUpdatesOnlyBothSpeakersInTheSelectedRoom()
    {
        var connection = new FakeConnection();
        var settings = Settings();
        Receiver Pair(string room, int start)
        {
            var peers = Enumerable.Range(start, 2).Select(i => Pod($"pod{i}") with
                { Address = $"127.0.0.{i}", StereoId = room }).ToArray();
            return peers[0] with { Id = $"stereo:{room}", Members = peers };
        }
        var bedroom = Pair("bedroom", 1);
        var living = Pair("living", 3);
        settings.SoftwareGroups.Add(new() { GroupMode = "multi_room", Members = [
            new() { ReceiverId = bedroom.Id }, new() { ReceiverId = living.Id }
        ] });
        var group = SoftwareStereo.Resolve([bedroom, living], settings).Single();
        await using var controller = new SessionController(new FakeFactory(connection), new FakeAudio(), timing: Fast with { Read = TimeSpan.FromSeconds(15) });
        await controller.StartAsync(group, settings);
        await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        foreach (var room in group.Members)
            connection.EmitData(new { @event = "device_volume", host = room.Address, volume_scope = room.Id, volume = 40, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.MemberVolumes?.ContainsKey(living.Id) == true);
        foreach (var value in new[] { 0, 65 })
        {
            var count = connection.Commands.Count(c => c.Command == "set_device_volume");
            var write = controller.SetDeviceVolumeAsync(bedroom.Id, value);
            await Until(() => connection.Commands.Count(c => c.Command == "set_device_volume") == count + 1);
            var command = connection.Commands.Last(c => c.Command == "set_device_volume").Parameters;
            Assert.Equal(bedroom.Id, command.Text("host"));
            Assert.Equal(value, command.Integer("volume"));
            connection.EmitData(new { @event = "device_volume", host = bedroom.Address, volume_scope = bedroom.Id, volume = value, sequence = command.Integer("sequence"), status = "confirmed", available = true });
            await write;
            Assert.True(controller.Snapshot.MemberVolumes![bedroom.Id].Available);
        }
        Assert.Equal(65, controller.Snapshot.MemberVolumes![bedroom.Id].Actual);
        Assert.Equal("confirmed", controller.Snapshot.MemberVolumes![bedroom.Id].Status);
        Assert.Equal(40, controller.Snapshot.MemberVolumes![living.Id].Actual);
    }
    [Fact]
    public async Task SoftwareGroupMemberVolumeTargetsOnlyItsHostAndGroupRemovalStopsPlayback()
    {
        var connection = new FakeConnection(); var (receiver, settings) = SoftwareGroup(); await using var controller = new SessionController(new FakeFactory(connection), new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        connection.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 28, sequence = 0, status = "confirmed", available = true });
        connection.EmitData(new { @event = "device_volume", host = "127.0.0.2", volume = 42, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.MemberVolumes?.Count == 2); Assert.False(controller.Snapshot.DeviceVolume!.Available);
        var update = controller.SetDeviceVolumeAsync("b", 55); await Until(() => connection.Commands.Any(c => c.Command == "set_device_volume"));
        var command = connection.Commands.Single(c => c.Command == "set_device_volume"); Assert.Equal("127.0.0.2", command.Parameters.Text("host")); Assert.Equal(55, command.Parameters.Number("volume"));
        connection.EmitData(new { @event = "device_volume", host = "127.0.0.2", volume = 55, sequence = command.Parameters.Integer("sequence"), status = "confirmed", available = true });
        await update;
        Assert.Equal("confirmed", controller.Snapshot.MemberVolumes!["b"].Status);
        Assert.Equal(28, controller.Snapshot.MemberVolumes!["a"].Actual);
        settings.SoftwareGroups.Clear(); await controller.UpdateSettingsAsync(settings); Assert.Equal(PlaybackState.Idle, controller.Snapshot.State); Assert.True(connection.Disposed);
    }
    [Fact]
    public async Task SoftwareGroupSwapRebuildsBothMembersAndKeepsCommonRate()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var factory = new FakeFactory(first, second); var (receiver, settings) = SoftwareGroup();
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast); await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.SoftwareGroups[0].Swap(); settings.SoftwareGroups[0].SampleRate = "48000"; var next = SoftwareStereo.Resolve(receiver.Members, settings).Single();
        await controller.UpdateReceiverAsync(next, settings); await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(first.Disposed); Assert.Equal(2, factory.OpenCount); var start = second.Commands.Single(c => c.Command == "start").Parameters; Assert.Equal(48000, start.Number("sample_rate")); Assert.Equal("127.0.0.2", start.GetProperty("peers")[0].Text("host"));
        Assert.Equal("left", start.GetProperty("peers")[0].GetProperty("profile").Text("channel"));
    }
    [Fact]
    public async Task SettingsOnlySoftwareSwapUpdatesRoutingAndUnknownReplacementStops()
    {
        var first = new FakeConnection(); var second = new FakeConnection(); var (receiver, settings) = SoftwareGroup();
        await using var controller = new SessionController(new FakeFactory(first, second), new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        settings.SoftwareGroups[0].Swap(); await controller.UpdateSettingsAsync(settings);
        await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("127.0.0.2", second.Commands.Single(c => c.Command == "start").Parameters.GetProperty("peers")[0].Text("host"));
        settings.SoftwareGroups[0].RightId = "undiscovered"; await controller.UpdateSettingsAsync(settings);
        Assert.Equal(PlaybackState.Error, controller.Snapshot.State); Assert.True(second.Disposed);
    }
    [Fact]
    public async Task SoftwareIdentityMigrationKeepsHostRoutingAndVolumeWithoutRestart()
    {
        var process = new FakeConnection(); var factory = new FakeFactory(process); var (receiver, settings) = SoftwareGroup();
        await using var controller = new SessionController(factory, new FakeAudio(), timing: Fast);
        await controller.StartAsync(receiver, settings); await Until(() => controller.Snapshot.State == PlaybackState.Streaming);
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 28, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.MemberVolumes?.ContainsKey("a") == true);
        ReceiverCatalog.ApplyMigrations(settings, new Dictionary<string, string> { ["a"] = "new-a" });
        var next = receiver with { Members = [receiver.Members[0] with { Id = "new-a" }, receiver.Members[1]] };
        await controller.UpdateReceiverAsync(next, settings);
        Assert.Equal(1, factory.OpenCount); Assert.Equal(28, controller.Snapshot.MemberVolumes!["new-a"].Actual); Assert.False(controller.Snapshot.MemberVolumes.ContainsKey("a"));
        process.EmitData(new { @event = "device_volume", host = "127.0.0.1", volume = 32, sequence = 0, status = "confirmed", available = true });
        await Until(() => controller.Snapshot.MemberVolumes?["new-a"].Actual == 32);
        var edit = controller.SetDeviceVolumeAsync("new-a", 55); await Until(() => process.Commands.Any(c => c.Command == "set_device_volume"));
        Assert.Equal("127.0.0.1", process.Commands.Single(c => c.Command == "set_device_volume").Parameters.Text("host"));
        await controller.StopAsync(); await edit;
    }
    // A manually awakened one-shot timer lets the test control both monotonic
    // time and an early wake-up without sleeping or scheduling real timers.
    internal sealed class ManualDeadlineClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        public TimeSpan? ArmedDelay { get { lock (_gate) return _timers.SingleOrDefault(t => t.Armed)?.Delay; } }
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new ManualTimer(this, callback, state);
                _timers.Add(timer); timer.Change(dueTime, period); return timer;
            }
        }
        public void WakeAfter(TimeSpan elapsed)
        {
            ManualTimer timer;
            lock (_gate)
            {
                Interlocked.Add(ref _ticks, elapsed.Ticks);
                timer = Assert.Single(_timers, t => t.Armed);
                timer.Armed = false;
            }
            timer.Fire();
        }
        private sealed class ManualTimer(ManualDeadlineClock owner, TimerCallback callback, object? state) : ITimer
        {
            public bool Armed;
            public TimeSpan Delay;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (owner._gate)
                {
                    if (!owner._timers.Contains(this)) return false;
                    Delay = dueTime;
                    Armed = dueTime != Timeout.InfiniteTimeSpan; return true;
                }
            }
            public void Fire() => callback(state);
            public void Dispose() { lock (owner._gate) { Armed = false; owner._timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
    private sealed class FakeFactory(params FakeConnection[] processes) : IEngineFactory
    {
        private readonly ConcurrentQueue<FakeConnection> _processes = new(processes);
        public int OpenCount;
        public IEngineConnection Open() { Interlocked.Increment(ref OpenCount); return _processes.TryDequeue(out var p) ? p : throw new IOException("unexpected engine spawn"); }
    }
    private sealed record EngineCommand(string Session, string CommandName, JsonElement Parameters) { public string Command => CommandName; }
    private sealed class FakeConnection(bool autoReady = true) : ICorrelatedEngineConnection
    {
        private readonly Channel<JsonElement> _events = Channel.CreateUnbounded<JsonElement>();
        public ConcurrentQueue<EngineCommand> Commands { get; } = new();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LeadReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount;
        public TaskCompletionSource PairSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DisposedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? BlockDispose { get; init; }
        public Func<EngineCommand, CancellationToken, Task>? BeforeSend { get; set; }
        public string Session { get; private set; } = "";
        public bool Disposed { get; private set; }
        public bool RespondHello { get; init; } = true;
        public bool SupportsForcedLatency { get; init; } = true;
        public bool SupportsSoundGlow { get; init; } = true;
        public bool SupportsAdaptiveLead { get; init; } = true;
        public bool SupportsDiagnostics { get; init; } = true;
        public bool SupportsInitialVolume { get; init; } = true;
        public bool SupportsOwnershipGuard { get; init; } = true;
        public bool SupportsReleaseWait { get; init; } = true;
        private int _latencyBase;
        private long _streamEpoch = 1;
        public object? ReceiverCapabilityResponse { get; init; }
        public TaskCompletionSource? GainEntered, GainGate;
        public async Task SendAsync(string session, string command, object? parameters, CancellationToken cancellation)
        {
            var outgoing = new EngineCommand(session, command, JsonSerializer.SerializeToElement(parameters ?? new { }));
            if (BeforeSend is { } beforeSend) await beforeSend(outgoing, cancellation);
            cancellation.ThrowIfCancellationRequested();
            Commands.Enqueue(outgoing);
            switch (command)
            {
                case "hello": Session = session; if (RespondHello) EmitHello(); break;
                case "get_receiver_capabilities": EmitData(ReceiverCapabilityResponse!); break;
                case "start": Session = session; _latencyBase = (int)outgoing.Parameters.Integer("latency_ms")!; Started.TrySetResult(); if (autoReady) Emit("streaming"); break;
                case "pair": Session = session; PairSent.TrySetResult(); Emit("pin_required"); break;
                case "pair_pin": Emit("paired"); break;
                case "stop": StopSent.TrySetResult(); _events.Writer.TryComplete(); break;
                case "set_gain": GainEntered?.TrySetResult(); if (GainGate is not null) await GainGate.Task.WaitAsync(cancellation); break;
            }
        }
        public ConcurrentQueue<string> DiagnosticIds { get; } = new();
        public Task SendCorrelatedAsync(string requestId, string session, string command, object? parameters, CancellationToken cancellation)
        {
            if (command == "diag_summary") DiagnosticIds.Enqueue(requestId);
            return SendAsync(session, command, parameters, cancellation);
        }
        public void EmitHello() => EmitData(new { @event = "hello", capabilities = new[] { "receiver_profiles", "software_stereo", "multi_room", "continuity", "buffered_audio", "member_volume", "receiver_password", "standby_release", "receiver_ownership_guard", "application_capture", "diagnostics" }.Where(c => (SupportsOwnershipGuard || c != "receiver_ownership_guard") && (SupportsDiagnostics || c != "diagnostics")).Concat(SupportsReleaseWait ? ["receiver_release_wait"] : Array.Empty<string>()).Concat(ReceiverCapabilityResponse is null ? [] : new[] { "receiver_capabilities" }).Concat(SupportsSoundGlow ? ["sound_glow_test", "player_artwork"] : Array.Empty<string>()).Concat(SupportsForcedLatency ? ["forced_latency"] : Array.Empty<string>()).Concat(SupportsAdaptiveLead ? ["adaptive_lead_v2"] : Array.Empty<string>()).Concat(SupportsInitialVolume ? ["initial_volume"] : Array.Empty<string>()).ToArray() });
        public void ConfirmLead(int extra)
        {
            var command = Commands.Last(c => c.Command == "set_lead");
            EmitData(new { @event = "lead_changed", applied_ms = extra, lead_extra_ms = extra,
                lead_sequence = command.Parameters.Integer("sequence"), session_epoch = _streamEpoch,
                baseline_ms = _latencyBase, effective_latency_ms = _latencyBase + extra,
                lead_ceiling_ms = 100, live_lead_supported = SupportsAdaptiveLead });
        }
        public void EmitData(object payload, string? session = null)
        {
            var data = JsonSerializer.SerializeToNode(payload)!.AsObject(); data["version"] = 1; data["session_id"] = session ?? Session;
            _events.Writer.TryWrite(JsonSerializer.SerializeToElement(data));
        }
        public void Emit(string kind, string? session = null, string? message = null, object? metrics = null)
        {
            if (kind == "resuming") ++_streamEpoch;
            if (kind == "streaming" && SupportsAdaptiveLead)
                EmitData(new { @event = kind, session_epoch = _streamEpoch, lead_sequence = 0,
                    baseline_ms = _latencyBase, lead_extra_ms = 0, effective_latency_ms = _latencyBase,
                    lead_ceiling_ms = 100, live_lead_supported = true }, session);
            else _events.Writer.TryWrite(JsonSerializer.SerializeToElement(new { version = 1, session_id = session ?? Session, @event = kind, message, metrics }));
        }
        public async ValueTask<JsonElement?> ReadAsync(CancellationToken cancellation)
        {
            Interlocked.Increment(ref ReadCount);
            if (Commands.Any(c => c.Command == "set_lead")) LeadReadStarted.TrySetResult();
            try { return await _events.Reader.ReadAsync(cancellation); } catch (ChannelClosedException) { return null; }
        }
        public Action? BeforeDispose;
        public async ValueTask DisposeAsync()
        {
            Disposing.TrySetResult();
            if (BlockDispose is not null) await BlockDispose.Task;
            BeforeDispose?.Invoke();
            Disposed = true; _events.Writer.TryComplete(); DisposedSignal.TrySetResult();
        }
    }
    private sealed class FakeAudio : IAudioService
    {
        public bool Muted;
        public bool? SavedMute;
        public int MuteCalls;
        public TaskCompletionSource? RestoreEntered, RestoreGate;
        public event Action? EndpointsChanged { add { } remove { } }
        public Task<string?> GetDefaultEndpointIdAsync() => Task.FromResult<string?>("default");
        public Task<IReadOnlyList<AudioEndpoint>> GetEndpointsAsync() => Task.FromResult<IReadOnlyList<AudioEndpoint>>([]);
        public Task MuteAsync(string? endpointId) { ++MuteCalls; SavedMute ??= Muted; Muted = true; return Task.CompletedTask; }
        public async Task RestoreAsync()
        {
            RestoreEntered?.TrySetResult();
            if (RestoreGate is not null) await RestoreGate.Task;
            if (SavedMute is { } original) { Muted = original; SavedMute = null; }
        }
    }
}
