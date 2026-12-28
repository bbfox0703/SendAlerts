namespace SendAlerts.Services;

/// <summary>
/// Shortens text to a service's message length limit
/// </summary>
internal static class TextTruncator
{
    private const string Ellipsis = "...";

    /// <summary>
    /// Limit text to maxLength UTF-16 units including the trailing "...", without splitting a surrogate pair.
    /// </summary>
    public static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength) return text;

        var cut = maxLength - Ellipsis.Length;
        if (cut <= 0) return string.Empty;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;

        return text[..cut] + Ellipsis;
    }
}
