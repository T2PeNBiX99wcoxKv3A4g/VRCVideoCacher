using System.Text.RegularExpressions;

namespace VRCVideoCacher.Services.YouTube;

public static partial class YouTubeUrlHelpers
{
    public static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(query))
            return result;

        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var key = Decode(separator >= 0 ? part[..separator] : part);
            var value = separator >= 0 ? Decode(part[(separator + 1)..]) : string.Empty;
            if (key.Length > 0)
                result[key] = value;
        }

        return result;
    }

    public static string? GetQueryValue(string? url, string name)
    {
        if (string.IsNullOrEmpty(url))
            return null;
        var question = url.IndexOf('?');
        if (question < 0)
            return null;
        var query = url[(question + 1)..];
        var hash = query.IndexOf('#');
        if (hash >= 0)
            query = query[..hash];
        return ParseQuery(query).GetValueOrDefault(name);
    }

    public static string SetQueryValue(string url, string name, string? value)
    {
        var hashIndex = url.IndexOf('#');
        var fragment = hashIndex >= 0 ? url[hashIndex..] : string.Empty;
        var withoutFragment = hashIndex >= 0 ? url[..hashIndex] : url;
        var questionIndex = withoutFragment.IndexOf('?');
        var baseUrl = questionIndex >= 0 ? withoutFragment[..questionIndex] : withoutFragment;
        var query = questionIndex >= 0 ? withoutFragment[(questionIndex + 1)..] : string.Empty;
        var parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries).ToList();
        var encodedName = Uri.EscapeDataString(name);
        var encodedValue = Uri.EscapeDataString(value ?? string.Empty);
        var found = false;
        for (var i = 0; i < parts.Count; i++)
        {
            var separator = parts[i].IndexOf('=');
            var key = separator >= 0 ? parts[i][..separator] : parts[i];
            if (!string.Equals(Decode(key), name, StringComparison.Ordinal))
                continue;
            parts[i] = $"{encodedName}={encodedValue}";
            found = true;
            break;
        }

        if (!found)
            parts.Add($"{encodedName}={encodedValue}");
        return $"{baseUrl}?{string.Join('&', parts)}{fragment}";
    }

    public static string? GetManifestNChallenge(string? manifestUrl)
    {
        if (string.IsNullOrEmpty(manifestUrl))
            return null;
        var match = ManifestNRegex().Match(manifestUrl);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string ReplaceManifestNChallenge(string manifestUrl, string oldChallenge, string newChallenge) =>
        manifestUrl.Replace($"/n/{oldChallenge}", $"/n/{newChallenge}", StringComparison.Ordinal);

    public static string? ParseSignatureCipherUrl(string? signatureCipher)
    {
        if (string.IsNullOrEmpty(signatureCipher))
            return null;
        var values = ParseQuery(signatureCipher);
        return values.GetValueOrDefault("url");
    }

    public static string? ParseSignatureCipherEncryptedSignature(string? signatureCipher)
    {
        if (string.IsNullOrEmpty(signatureCipher))
            return null;
        var values = ParseQuery(signatureCipher);
        return values.GetValueOrDefault("s");
    }

    public static string ParseSignatureCipherParameter(string? signatureCipher) =>
        !string.IsNullOrEmpty(signatureCipher)
            ? ParseQuery(signatureCipher).GetValueOrDefault("sp") ?? "signature"
            : "signature";

    public static string BuildSignatureChallenge(int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = (char)i;
        return new string(chars);
    }

    public static string? SolveSignature(string encryptedSignature, string? sigFunction)
    {
        if (string.IsNullOrEmpty(sigFunction) || sigFunction.Length == 0)
            return null;
        var chars = new char[sigFunction.Length];
        for (var i = 0; i < sigFunction.Length; i++)
        {
            var index = sigFunction[i];
            if (index >= encryptedSignature.Length)
                return null;
            chars[i] = encryptedSignature[index];
        }

        return new string(chars);
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace("+", " "));

    [GeneratedRegex(@"/n/([^/]+)/")]
    private static partial Regex ManifestNRegex();
}
