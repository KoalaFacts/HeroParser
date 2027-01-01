using System.Text.RegularExpressions;

namespace HeroParser.Tests.JsonLines;

/// <summary>
/// Repeats a comparison with <see cref="System.Text.Json.JsonSerializer"/> after a regex timeout.
/// The serializer reads enum names with a regex that has a short time limit, so a machine that stalls
/// makes it throw <see cref="RegexMatchTimeoutException"/> for valid input.
/// </summary>
internal static class SerializerTimeout
{
    private const int MAX_ATTEMPTS = 5;

    public static void Retry(Action comparison)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                comparison();
                return;
            }
            catch (Exception ex) when (attempt < MAX_ATTEMPTS && (ex is RegexMatchTimeoutException || IsCauseOf(ex)))
            {
            }
        }
    }

    /// <summary>Whether <paramref name="exception"/> wraps the timeout.</summary>
    public static bool IsCauseOf(Exception exception) => exception.InnerException is RegexMatchTimeoutException;
}
