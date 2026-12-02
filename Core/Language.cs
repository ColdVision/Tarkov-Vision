using System.Globalization;

namespace TarkovVision.Core;

internal static class Language
{
    private static volatile bool english = !string.Equals(
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ru", StringComparison.OrdinalIgnoreCase);

    internal static bool IsEnglish => english;
    internal static string Code => english ? "en" : "ru";

    internal static string SystemDefault() =>
        string.Equals(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "ru", StringComparison.OrdinalIgnoreCase)
            ? "ru"
            : "en";

    internal static string Normalize(string? code) =>
        string.Equals(code, "en", StringComparison.OrdinalIgnoreCase) ? "en"
        : string.Equals(code, "ru", StringComparison.OrdinalIgnoreCase) ? "ru"
        : SystemDefault();

    internal static void Apply(string? code) =>
        english = string.Equals(Normalize(code), "en", StringComparison.OrdinalIgnoreCase);

    internal static string Text(string russian, string englishText) =>
        english ? englishText : russian;
}
