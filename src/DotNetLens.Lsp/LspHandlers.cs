using System.Text.Json;
using DotNetLensLsp.Protocol;
using StreamJsonRpc;

namespace DotNetLensLsp;

/// <summary>
/// JSON-RPC target for the LSP methods this server handles.
/// </summary>
internal sealed class LspHandlers
{
    internal const string ServerName = "dotnet-lens-lsp";
    private const string PublishDiagnosticsMethod = "textDocument/publishDiagnostics";

    private static readonly string ServerVersion =
        typeof(LspHandlers).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private JsonRpc? _rpc;

    public Task ExitRequested => _exit.Task;

    public bool ShutdownRequested { get; private set; }

    public void Attach(JsonRpc rpc) => _rpc = rpc;

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public InitializeResult Initialize(JsonElement @params) =>
        new(
            new ServerCapabilities(
                new TextDocumentSyncOptions(OpenClose: true, Change: 1, Save: new SaveOptions(IncludeText: true)),
                DefinitionProvider: true,
                ReferencesProvider: true),
            new ServerInfo(ServerName, ServerVersion));

    [JsonRpcMethod("initialized", UseSingleObjectParameterDeserialization = true)]
    public void Initialized(JsonElement @params)
    {
    }

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        ShutdownRequested = true;
        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => _exit.TrySetResult();

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public Task DidOpen(JsonElement @params) => PublishProbeDiagnosticAsync(@params);

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public Task DidChange(JsonElement @params) => PublishProbeDiagnosticAsync(@params);

    [JsonRpcMethod("textDocument/didSave", UseSingleObjectParameterDeserialization = true)]
    public Task DidSave(JsonElement @params) => PublishProbeDiagnosticAsync(@params);

    [JsonRpcMethod("textDocument/definition", UseSingleObjectParameterDeserialization = true)]
    public LspLocation[]? Definition(JsonElement @params) => null;

    [JsonRpcMethod("textDocument/references", UseSingleObjectParameterDeserialization = true)]
    public LspLocation[] References(JsonElement @params) => [];

    // Spike stub: a fixed diagnostic proves whether the client shows published diagnostics at all.
    private Task PublishProbeDiagnosticAsync(JsonElement @params)
    {
        var uri = @params.GetProperty("textDocument").GetProperty("uri").GetString()!;
        var range = new LspRange(new LspPosition(0, 0), new LspPosition(0, 1));
        var diagnostic = new LspDiagnostic(range, Severity: 1, ServerName, "dotnet-lens-lsp probe diagnostic");
        return _rpc!.NotifyWithParameterObjectAsync(PublishDiagnosticsMethod, new PublishDiagnosticsParams(uri, [diagnostic]));
    }
}
