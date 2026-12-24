using System.Text.RegularExpressions;

namespace Gheychi.Core.Services;

/// <summary>A conversation sent the user to the map app for a place.</summary>
public static partial class PlaceRequest
{
    private const long WaitMs = 5 * 60 * 1000;

    /// <summary>Whether a text shared now is still the answer. A clock that was set back makes it none.</summary>
    public static bool IsAnswered(long askedAtMs, long nowMs) => nowMs - askedAtMs is >= 0 and <= WaitMs;

    /// <summary>Whether a shared text can be a place: map apps share a link or the coordinates.</summary>
    public static bool IsPlace(string text) =>
        CoordinatesRegex().IsMatch(text) || TextLinker.Find(text)?.Any(link => link.Kind == LinkKind.Url) == true;

    // "geo:35.7,51.4", "35.68920, 51.38900", "35.6892\u00B0 N, 51.3890\u00B0 E". With fewer decimals it could be two prices.
    [GeneratedRegex(@"\bgeo:[+-]?\d|(?<![\d.])[+-]?\d{1,3}[.\u066B]\d{4,}\u00B0?\s?[NS]?(?:\s*[,;\u060C]\s*|\s+)[+-]?\d{1,3}[.\u066B]\d{4,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoordinatesRegex();
}
