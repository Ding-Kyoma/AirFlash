using System.Text;

namespace AirFlash.Core;

public static class ReceiverPassword
{
    private const int MaximumBytes = 256;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    // Match the native password contract without trimming or replacing characters.
    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaximumBytes || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
            return false;
        try { return StrictUtf8.GetByteCount(value) <= MaximumBytes; }
        catch (EncoderFallbackException) { return false; }
    }
}
