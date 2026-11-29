using System.Text.RegularExpressions;
using ISTDocAi.Domain.Dtos.DocAi;

namespace ISTDocAi.Application.Services.DocAi.Iso6346Service;

public static class SealNumberNormalizer
{
    private static readonly Regex LeadingLabel = new(
        // The label must end in a separator: "SEAL001" may be the printed seal itself, so it stays as is.
        @"\A/?SEAL(?:\s*(?:NUMBER|NO))?(?=[#:\s.]|\z)[#:\s.]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static ExtractedField? Normalize(ExtractedField? seal)
    {
        if (seal is null || string.IsNullOrWhiteSpace(seal.Value)) return seal;

        var original = seal.Value;
        var cleaned = original.TrimStart();
        var end = cleaned.Length;
        while (end > 0 && (char.IsWhiteSpace(cleaned[end - 1]) || cleaned[end - 1] is ',' or ';' or '.'))
            end--;

        cleaned = LeadingLabel.Replace(cleaned[..end], string.Empty);
        if (cleaned == original || !cleaned.Any(char.IsLetterOrDigit)) return seal;

        return seal with { Value = cleaned, RawText = seal.RawText ?? original };
    }
}
