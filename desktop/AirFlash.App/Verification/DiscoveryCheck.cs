using AirFlash.Core;

namespace AirFlash.App.Verification;

internal static class DiscoveryCheck
{
    internal static async Task<int> RunAsync(IDiscoveryService discovery, Func<Task> observe, Action<object> writeReport)
    {
        var gate = new object();
        Receiver[] receivers = [];
        var errors = new List<string>();
        void Changed(IReadOnlyList<Receiver> value) { lock (gate) receivers = value.ToArray(); }
        void Failed(string detail) { lock (gate) errors.Add(detail); }

        discovery.Changed += Changed;
        discovery.Failed += Failed;
        try
        {
            discovery.Start();
            await observe();
            Receiver[] observedReceivers;
            string[] observedErrors;
            lock (gate)
            {
                observedReceivers = receivers;
                observedErrors = errors.ToArray();
            }
            var ok = observedErrors.Length == 0;
            writeReport(new { ok, receivers = observedReceivers, errors = observedErrors });
            return ok ? 0 : 1;
        }
        finally
        {
            discovery.Changed -= Changed;
            discovery.Failed -= Failed;
        }
    }
}
