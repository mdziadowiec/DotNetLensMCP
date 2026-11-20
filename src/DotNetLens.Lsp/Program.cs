using DotNetLensLsp;

// Take the raw stdio streams for the protocol first, then point Console.Out at stderr so that
// no stray Console.Write anywhere in the process can corrupt the LSP framing on stdout.
var stdout = Console.OpenStandardOutput();
var stdin = Console.OpenStandardInput();
Console.SetOut(Console.Error);

var logPath = ArgumentValue(args, "--log")
    ?? Environment.GetEnvironmentVariable("DOTNET_LENS_LSP_LOG")
    ?? Path.Combine(Path.GetTempPath(), "dotnet-lens-lsp", $"lsp-{Environment.ProcessId}.log");

var options = new LspServerOptions(LogPath: logPath, SolutionPath: ArgumentValue(args, "--solution"));
await using var server = new LspServer(stdin, stdout, options);
return await server.RunAsync();

static string? ArgumentValue(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}
