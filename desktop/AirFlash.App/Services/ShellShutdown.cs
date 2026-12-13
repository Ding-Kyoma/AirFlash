namespace AirFlash.App.Services;

internal static class ShellShutdown
{
    internal static async Task RunAsync(Action<Exception> report, Action shutdown, params Func<ValueTask>[] steps)
    {
        List<Exception> failures = [];
        try
        {
            // Windows and the owned single-instance mutex must be released on the dispatcher.
            foreach (var step in steps)
            {
                try { await step(); }
                catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count == 1) report(failures[0]);
            else if (failures.Count > 1) report(new AggregateException(failures));
        }
        finally { shutdown(); }
    }

    internal static Func<ValueTask> Sync(Action step) => () =>
    {
        step();
        return ValueTask.CompletedTask;
    };
}
