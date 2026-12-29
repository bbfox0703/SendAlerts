using SendAlerts.Services;

namespace SendAlerts.Tests;

public class TextTruncatorTests
{
    [Theory]
    [InlineData("", 5, "")]
    [InlineData("abcde", 5, "abcde")]
    [InlineData("abcdef", 5, "ab...")]
    [InlineData("abcdef", 4, "a...")]
    [InlineData("abcdef", 3, "")]
    [InlineData("abcdef", 0, "")]
    [InlineData("abcdef", -10, "")]
    public void Truncate_VariousLengths_StaysWithinLimit(string text, int maxLength, string expected)
    {
        Assert.Equal(expected, TextTruncator.Truncate(text, maxLength));
    }

    [Theory]
    [InlineData("ab\U0001F600cdef", 6, "ab...")]            // the cut would fall inside the pair
    [InlineData("ab\U0001F600cdef", 7, "ab\U0001F600...")]  // the cut falls right after the pair
    [InlineData("\U0001F600\U0001F600\U0001F600", 4, "...")]
    [InlineData("\U0001F600\U0001F600", 4, "\U0001F600\U0001F600")]
    public void Truncate_SurrogatePairs_AreNeverSplit(string text, int maxLength, string expected)
    {
        Assert.Equal(expected, TextTruncator.Truncate(text, maxLength));
    }
}
