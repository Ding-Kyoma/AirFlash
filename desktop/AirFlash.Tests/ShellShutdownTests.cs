using AirFlash.App.Services;
using Xunit;
namespace AirFlash.Tests;

public sealed class ShellShutdownTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("save-fails")]
    [InlineData("engine-and-tray-fail")]
    public async Task QuitWaitsForEachStepAndReportsFailuresAfterAllCleanup(string outcome)
    {
        var calls = new List<string>();
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveError = new IOException("Synthetic save failure");
        var engineError = new IOException("Synthetic engine failure");
        var trayError = new InvalidOperationException("Synthetic tray failure");
        Exception? reported = null;
        var operation = ShellShutdown.RunAsync(error => { calls.Add("report"); reported = error; },
            () => calls.Add("shutdown"),
            async () => { calls.Add("save"); await save.Task; if (outcome == "save-fails") throw saveError; },
            ShellShutdown.Sync(() => calls.Add("recovery")),
            ShellShutdown.Sync(() => calls.Add("settings")),
            async () =>
            {
                calls.Add("engine"); entered.TrySetResult();
                await release.Task;
                if (outcome == "engine-and-tray-fail") throw engineError;
            },
            ShellShutdown.Sync(() => calls.Add("view model")),
            ShellShutdown.Sync(() => { calls.Add("tray"); if (outcome == "engine-and-tray-fail") throw trayError; }),
            ShellShutdown.Sync(() => calls.Add("panel")),
            ShellShutdown.Sync(() => calls.Add("listener")),
            ShellShutdown.Sync(() => calls.Add("theme")));
        try
        {
            Assert.Equal(["save"], calls);
            save.TrySetResult();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(["save", "recovery", "settings", "engine"], calls);
        }
        finally
        {
            save.TrySetResult();
            release.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
        var expected = new List<string> { "save", "recovery", "settings", "engine", "view model", "tray", "panel", "listener", "theme" };
        if (outcome != "success") expected.Add("report");
        expected.Add("shutdown");
        Assert.Equal(expected, calls);
        if (outcome == "save-fails") Assert.Same(saveError, reported);
        else if (outcome == "engine-and-tray-fail")
            Assert.Equal([engineError, trayError], Assert.IsType<AggregateException>(reported).InnerExceptions);
        else Assert.Null(reported);
    }

    [Fact]
    public async Task QuitStillShutsDownWhenReportingAnEarlierFailureThrows()
    {
        var failure = new IOException("Synthetic recovery failure");
        var logFailure = new IOException("Synthetic log failure");
        var exited = false;
        Exception? reported = null;
        var error = await Assert.ThrowsAsync<IOException>(() => ShellShutdown.RunAsync(
            exception => { reported = exception; throw logFailure; },
            () => exited = true,
            ShellShutdown.Sync(() => throw failure)));
        Assert.Same(failure, reported);
        Assert.Same(logFailure, error);
        Assert.True(exited);
    }
}
