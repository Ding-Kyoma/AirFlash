using AirFlash.Core;

namespace AirFlash.App.ViewModels;

internal static class ErrorDetailsText
{
    public static string For(SessionSnapshot snapshot, string notice)
    {
        var fault = snapshot.CurrentFault?.Detail;
        if (string.IsNullOrWhiteSpace(fault) && snapshot.State is PlaybackState.Error or PlaybackState.Preempted)
            fault = snapshot.Message;
        if (string.IsNullOrWhiteSpace(fault)) return string.IsNullOrWhiteSpace(notice) ? "" : notice;
        if (string.IsNullOrWhiteSpace(notice) || notice == fault) return fault;
        return fault + Environment.NewLine + Environment.NewLine + notice;
    }
}
