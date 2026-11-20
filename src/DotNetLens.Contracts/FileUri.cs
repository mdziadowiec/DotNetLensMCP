namespace DotNetLensMcp;

/// <summary>
/// Converts between <c>file:</c> URIs, as editors send them, and local file paths.
/// </summary>
public static class FileUri
{
    /// <summary>
    /// Converts a <c>file:</c> URI to a full local path.
    /// </summary>
    /// <remarks>
    /// Accepts the spellings clients use on Windows, such as <c>file:///d%3A/src/a.vb</c> (encoded
    /// colon, lower-case drive) and <c>file:///D:/src/a.vb</c>.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="uri"/> is not an absolute <c>file:</c> URI.</exception>
    public static string ToLocalPath(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !parsed.IsFile)
            throw new ArgumentException($"Not an absolute file URI: '{uri}'.", nameof(uri));

        // Decode the path ourselves: Uri.LocalPath does not recognize a drive written as "d%3A".
        var path = Uri.UnescapeDataString(parsed.AbsolutePath);
        if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
            path = path[1..];
        if (!string.IsNullOrEmpty(parsed.Host))
            path = $"//{parsed.Host}{path}";

        return Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// Converts a local path to an escaped <c>file:</c> URI, such as <c>file:///D:/src/a%20b.vb</c>.
    /// </summary>
    public static string FromLocalPath(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;
}
