using System.Text;

namespace DotNetLensLsp;

/// <summary>
/// Reads and writes LSP base-protocol frames (<c>Content-Length</c> header, blank line, body).
/// </summary>
internal static class FramePump
{
    private const string ContentLengthHeader = "Content-Length";

    /// <summary>
    /// Reads one frame and returns its body, or <see langword="null"/> when the stream ends.
    /// </summary>
    /// <exception cref="InvalidDataException">The header block has no valid <c>Content-Length</c>.</exception>
    public static async Task<byte[]?> ReadFrameAsync(Stream source, CancellationToken ct)
    {
        var header = new List<byte>(64);
        var one = new byte[1];
        while (!EndsWithBlankLine(header))
        {
            if (await source.ReadAsync(one, ct) == 0)
                return null;
            header.Add(one[0]);
        }

        var contentLength = ParseContentLength(Encoding.ASCII.GetString(header.ToArray()));
        var body = new byte[contentLength];
        try
        {
            await source.ReadExactlyAsync(body, ct);
        }
        catch (EndOfStreamException)
        {
            return null;
        }

        return body;
    }

    /// <summary>
    /// Writes <paramref name="body"/> as one frame and flushes the stream.
    /// </summary>
    public static async Task WriteFrameAsync(Stream destination, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var header = Encoding.ASCII.GetBytes($"{ContentLengthHeader}: {body.Length}\r\n\r\n");
        await destination.WriteAsync(header, ct);
        await destination.WriteAsync(body, ct);
        await destination.FlushAsync(ct);
    }

    private static bool EndsWithBlankLine(List<byte> header) =>
        header.Count >= 4
        && header[^4] == '\r' && header[^3] == '\n'
        && header[^2] == '\r' && header[^1] == '\n';

    private static int ParseContentLength(string headerBlock)
    {
        foreach (var line in headerBlock.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
                continue;

            var name = line[..separator].Trim();
            if (name.Equals(ContentLengthHeader, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line[(separator + 1)..].Trim(), out var length)
                && length >= 0)
            {
                return length;
            }
        }

        throw new InvalidDataException($"LSP frame header has no valid {ContentLengthHeader}: '{headerBlock.Trim()}'.");
    }
}
