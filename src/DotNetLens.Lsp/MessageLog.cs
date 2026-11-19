using System.Text;

namespace DotNetLensLsp;

/// <summary>
/// Appends every LSP message to a file, one line per message: <c>&lt;UTC timestamp&gt; &lt;-- | --&gt; &lt;json&gt;</c>.
/// <c>&lt;--</c> marks client-to-server traffic and <c>--&gt;</c> server-to-client traffic.
/// </summary>
internal sealed class MessageLog : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly Lock _gate = new();

    public MessageLog(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
    }

    public void Append(bool fromClient, ReadOnlySpan<byte> body)
    {
        // JSON strings cannot contain raw line breaks, so replacing them keeps the body valid JSON
        // while guaranteeing one message per line.
        var json = Encoding.UTF8.GetString(body).ReplaceLineEndings(" ");
        var arrow = fromClient ? "<--" : "-->";
        lock (_gate)
        {
            _writer.WriteLine($"{DateTime.UtcNow:O} {arrow} {json}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer.Dispose();
        }
    }
}
