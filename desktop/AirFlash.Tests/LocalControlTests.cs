using AirFlash.App.Services;
using Xunit;

namespace AirFlash.Tests;

public sealed class LocalControlTests
{
    [Theory]
    [InlineData("status", true)]
    [InlineData("connect", true)]
    [InlineData("disconnect", true)]
    [InlineData("activate", false)]
    [InlineData("1", false)]
    [InlineData("CONNECT", false)]
    public void CommandsAreAnExplicitAllowlist(string text, bool valid)
        => Assert.Equal(valid, LocalControl.TryParse(text, out _));

    [Fact]
    public async Task LocalPipeRoutesRequestsAndRejectsUnknownCommands()
    {
        var name = "AirFlash.Test.Control." + Guid.NewGuid().ToString("N");
        var seen = new List<LocalControlCommand>();
        await using var server = new LocalControl(name, (command, _) =>
        {
            seen.Add(command);
            return Task.FromResult(new LocalControlReply(true, command.ToString().ToLowerInvariant(), "idle"));
        }, _ => { });
        foreach (var command in new[] { LocalControlCommand.Status, LocalControlCommand.Connect, LocalControlCommand.Disconnect })
        {
            var reply = await LocalControl.SendAsync(name, command);
            Assert.True(reply.Ok);
            Assert.Equal(command.ToString().ToLowerInvariant(), reply.Result);
            Assert.Equal("idle", reply.State);
        }
        var invalid = await LocalControl.SendAsync(name, (LocalControlCommand)255);
        Assert.False(invalid.Ok);
        Assert.Equal("invalid_command", invalid.Result);
        Assert.Equal(new[] { LocalControlCommand.Status, LocalControlCommand.Connect, LocalControlCommand.Disconnect }, seen);
    }

    [Fact]
    public async Task CliWritesJsonAndReturnsAnExitCode()
    {
        var name = "AirFlash.Test.Control." + Guid.NewGuid().ToString("N");
        await using var server = new LocalControl(name, (command, _) =>
            Task.FromResult(new LocalControlReply(command == LocalControlCommand.Status, "test", "idle")), _ => { });
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Assert.Equal(2, LocalControl.Run(name, ["--control", "unknown", "--output", path]));
            Assert.False(File.Exists(path));
            Assert.Equal(0, await Task.Run(() => LocalControl.Run(name, ["--control", "status", "--output", path])));
            using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)))
                Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, await Task.Run(() => LocalControl.Run(name, ["--control", "disconnect", "--output", path])));
            using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)))
                Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CommandFailureDoesNotDisableTheListener()
    {
        var name = "AirFlash.Test.Control." + Guid.NewGuid().ToString("N");
        await using var server = new LocalControl(name, (command, _) => command == LocalControlCommand.Connect
            ? Task.FromException<LocalControlReply>(new InvalidOperationException())
            : Task.FromResult(new LocalControlReply(true, "status")), _ => { });
        Assert.Equal("operation_failed", (await LocalControl.SendAsync(name, LocalControlCommand.Connect)).Result);
        Assert.True((await LocalControl.SendAsync(name, LocalControlCommand.Status)).Ok);
    }
}
