using System.Text;
using System.Text.Json;

namespace DotNetLensLsp;

/// <summary>
/// The documents the client has open, keyed by local path, with the exact URI string the client used
/// (diagnostics must be published under that spelling) and the current text.
/// </summary>
internal sealed class OpenDocuments
{
    private readonly Dictionary<string, OpenDocument> _byPath = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public IEnumerable<OpenDocument> All => _byPath.Values;

    public void Open(string uri, string path, string text) => _byPath[path] = new OpenDocument(uri, path, text);

    public bool TryGet(string path, out OpenDocument document) => _byPath.TryGetValue(path, out document!);

    public void SetText(string path, string text)
    {
        if (_byPath.TryGetValue(path, out var document))
            _byPath[path] = document with { Text = text };
    }

    public void Close(string path) => _byPath.Remove(path);

    /// <summary>
    /// Applies <c>contentChanges</c> in order: an entry with a <c>range</c> replaces that range,
    /// an entry without one replaces the whole text.
    /// </summary>
    public static string ApplyChanges(string text, JsonElement contentChanges)
    {
        foreach (var change in contentChanges.EnumerateArray())
        {
            var newText = change.GetProperty("text").GetString() ?? string.Empty;
            if (!change.TryGetProperty("range", out var range) || range.ValueKind != JsonValueKind.Object)
            {
                text = newText;
                continue;
            }

            var start = OffsetOf(text, range.GetProperty("start"));
            var end = Math.Max(start, OffsetOf(text, range.GetProperty("end")));
            text = new StringBuilder(text.Length + newText.Length)
                .Append(text, 0, start)
                .Append(newText)
                .Append(text, end, text.Length - end)
                .ToString();
        }

        return text;
    }

    // LSP positions are (line, UTF-16 character); lines end at \r\n, \n or \r. Positions past the
    // end of a line or of the text clamp to it.
    private static int OffsetOf(string text, JsonElement position)
    {
        var line = position.GetProperty("line").GetInt32();
        var character = position.GetProperty("character").GetInt32();

        var offset = 0;
        for (var current = 0; current < line && offset < text.Length; offset++)
        {
            if (text[offset] == '\n' || (text[offset] == '\r' && (offset + 1 >= text.Length || text[offset + 1] != '\n')))
                current++;
        }

        var lineEnd = offset;
        while (lineEnd < text.Length && text[lineEnd] != '\r' && text[lineEnd] != '\n')
            lineEnd++;

        return Math.Min(offset + Math.Max(0, character), lineEnd);
    }
}

internal sealed record OpenDocument(string Uri, string Path, string Text);
