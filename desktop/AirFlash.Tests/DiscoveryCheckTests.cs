using System.Text.Json;
using AirFlash.App.Verification;
using AirFlash.Core;
using Xunit;

namespace AirFlash.Tests;

public sealed class DiscoveryCheckTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonAndExitCodeUseTheSameObservation(bool earlyFailure)
    {
        using var discovery = new Probe();
        JsonElement report = default;
        var exitCode = await DiscoveryCheck.RunAsync(discovery, () =>
        {
            // A provider may reuse its list after publishing the observed receiver.
            discovery.Items.Clear();
            if (earlyFailure) discovery.Fail("during observation");
            return Task.CompletedTask;
        }, value =>
        {
            discovery.Publish();
            discovery.Fail("during serialization");
            report = JsonSerializer.SerializeToElement(value);
        });

        Assert.Equal(earlyFailure ? 1 : 0, exitCode);
        Assert.Equal(!earlyFailure, report.GetProperty("ok").GetBoolean());
        Assert.Equal("observed", Assert.Single(report.GetProperty("receivers").EnumerateArray()).GetProperty("Id").GetString());
        Assert.Equal(earlyFailure ? new[] { "during observation" } : Array.Empty<string>(),
            report.GetProperty("errors").EnumerateArray().Select(error => error.GetString()));
    }

    private sealed class Probe : IDiscoveryService
    {
        public List<Receiver> Items { get; } = [new("observed", "Synthetic receiver", "192.0.2.1")];
        public event Action<IReadOnlyList<Receiver>>? Changed;
        public event Action<string>? Failed;
        public event Action<bool>? RunningChanged { add { } remove { } }
        public void Start() => Publish();
        public void Publish() => Changed?.Invoke(Items);
        public void Fail(string detail) => Failed?.Invoke(detail);
        public void Stop() { }
        public void SetInterface(string id) { }
        public void Dispose() { }
    }
}
