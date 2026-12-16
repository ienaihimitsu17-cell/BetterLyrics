using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.RegularExpressions;

namespace Flow;

// Only for display text at the provider boundary. Never decode URLs, ids or user input.
internal static partial class ExternalText
{
    // Some providers escape the leading ampersand a second time. Consume both
    // layers in one match, without recursively interpreting the resulting text.
    [GeneratedRegex(@"&(?:(?:amp|#0*38|#[xX]0*26);)?(?:[a-zA-Z][a-zA-Z0-9]*|#[0-9]+|#[xX][a-fA-F0-9]+);")]
    internal static partial Regex Entity();

    [return: NotNullIfNotNull(nameof(text))]
    public static string? Decode(string? text) => text == null || !text.Contains('&') ? text :
        Entity().Replace(text, m => DecodeEntity(m.Value));

    internal static string DecodeEntity(string entity)
    {
        var value = WebUtility.HtmlDecode(entity);
        return value.Length > 1 && value[0] == '&' ? WebUtility.HtmlDecode(value) : value;
    }
}
