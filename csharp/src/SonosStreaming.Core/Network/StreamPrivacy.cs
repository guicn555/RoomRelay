using System.Text.RegularExpressions;

namespace SonosStreaming.Core.Network;

public static partial class StreamPrivacy
{
    // Covers HTTP, Sonos radio URIs and bare request paths in historical logs.
    [GeneratedRegex(@"/stream/[0-9a-f]{16}(?=\.|[/?\s]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StreamToken();

    public static string Redact(string text) => StreamToken().Replace(text, "/stream/[redacted]");
}
