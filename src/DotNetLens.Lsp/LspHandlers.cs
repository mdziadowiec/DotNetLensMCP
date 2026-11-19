using System.Text.Json;
using DotNetLensLsp.Protocol;
using DotNetLensMcp;
using StreamJsonRpc;

namespace DotNetLensLsp;

/// <summary>
/// JSON-RPC target for the LSP methods this server handles. Every method that touches documents
/// or the workspace runs on one <see cref="RequestQueue"/>, in arrival order.
/// </summary>
internal sealed class LspHandlers
{
    internal const string ServerName = "dotnet-lens-lsp";
    private const string PublishDiagnosticsMethod = "textDocument/publishDiagnostics";

    private static readonly string ServerVersion =
        typeof(LspHandlers).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly RequestQueue _queue = new();
    private readonly OpenDocuments _documents = new();
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _solutionLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RoslynService _service;
    private readonly string? _solutionPath;
    private JsonRpc? _rpc;
    private string? _rootPath;
    private SolutionState _state;

    public LspHandlers(LspServerOptions options)
    {
        _service = options.Service ?? new RoslynService();
        OwnsService = options.Service is null;
        _solutionPath = options.SolutionPath;
        if (_service.IsSolutionLoaded)
        {
            _state = SolutionState.Loaded;
            _solutionLoaded.TrySetResult();
        }
    }

    private enum SolutionState
    {
        NotStarted,
        Loading,
        Loaded,
        None,
    }

    public Task ExitRequested => _exit.Task;

    public bool ShutdownRequested { get; private set; }

    /// <summary>
    /// Completes when the background solution load has finished, successfully or not.
    /// </summary>
    public Task SolutionLoaded => _solutionLoaded.Task;

    public bool OwnsService { get; }

    /// <summary>
    /// The background solution load, or <see langword="null"/> when none was started.
    /// </summary>
    public Task? LoadTask { get; private set; }

    public RoslynService Service => _service;

    public void Attach(JsonRpc rpc) => _rpc = rpc;

    public void Stop() => _queue.Complete();

    [JsonRpcMethod("initialize", UseSingleObjectParameterDeserialization = true)]
    public InitializeResult Initialize(JsonElement @params)
    {
        _rootPath = WorkspaceRootOf(@params);
        return new InitializeResult(
            new ServerCapabilities(
                new TextDocumentSyncOptions(OpenClose: true, Change: 1, Save: new SaveOptions(IncludeText: true)),
                DefinitionProvider: true,
                ReferencesProvider: true),
            new ServerInfo(ServerName, ServerVersion));
    }

    [JsonRpcMethod("initialized", UseSingleObjectParameterDeserialization = true)]
    public Task Initialized(JsonElement @params) => _queue.EnqueueAsync(() =>
    {
        if (_state != SolutionState.NotStarted)
            return Task.CompletedTask;

        string? solution;
        try
        {
            solution = SolutionLocator.Find(
                _solutionPath, Environment.GetEnvironmentVariable("DOTNET_SOLUTION_PATH"), _rootPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{ServerName}] Solution discovery failed: {ex.Message}");
            solution = null;
        }

        if (solution is null)
        {
            Console.Error.WriteLine($"[{ServerName}] No solution found (workspace root: {_rootPath ?? "<none>"}).");
            _state = SolutionState.None;
            _solutionLoaded.TrySetResult();
            return Task.CompletedTask;
        }

        // The load runs off the queue so requests keep being answered (with empty results) meanwhile.
        _state = SolutionState.Loading;
        LoadTask = Task.Run(() => LoadInBackgroundAsync(solution));
        return Task.CompletedTask;
    });

    [JsonRpcMethod("shutdown")]
    public object? Shutdown()
    {
        ShutdownRequested = true;
        return null;
    }

    [JsonRpcMethod("exit")]
    public void Exit() => _exit.TrySetResult();

    [JsonRpcMethod("textDocument/didOpen", UseSingleObjectParameterDeserialization = true)]
    public Task DidOpen(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var textDocument = @params.GetProperty("textDocument");
        var uri = textDocument.GetProperty("uri").GetString()!;
        var path = FileUri.ToLocalPath(uri);
        var text = textDocument.GetProperty("text").GetString() ?? string.Empty;

        _documents.Open(uri, path, text);
        await ApplyTextAsync(path, text);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/didChange", UseSingleObjectParameterDeserialization = true)]
    public Task DidChange(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var path = PathOf(@params);
        if (!_documents.TryGet(path, out var document))
            return;

        var text = OpenDocuments.ApplyChanges(document.Text, @params.GetProperty("contentChanges"));
        _documents.SetText(path, text);
        await ApplyTextAsync(path, text);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/didSave", UseSingleObjectParameterDeserialization = true)]
    public Task DidSave(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var path = PathOf(@params);
        if (!_documents.TryGet(path, out _))
            return;

        // Claude Code sends didSave without text even when includeText is advertised.
        var text = @params.TryGetProperty("text", out var saved) && saved.ValueKind == JsonValueKind.String
            ? saved.GetString()!
            : await ReadDiskTextAsync(path);
        if (text is null)
            return;

        _documents.SetText(path, text);
        await ApplyTextAsync(path, text);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/didClose", UseSingleObjectParameterDeserialization = true)]
    public Task DidClose(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        var path = PathOf(@params);
        if (!_documents.TryGet(path, out var document))
            return;

        _documents.Close(path);
        if (await ReadDiskTextAsync(path) is { } diskText)
            await ApplyTextAsync(path, diskText);

        await PublishAsync(document.Uri, []);
        await PublishOpenDocumentsAsync();
    });

    [JsonRpcMethod("textDocument/definition", UseSingleObjectParameterDeserialization = true)]
    public Task<LspLocation[]> Definition(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        if (_state != SolutionState.Loaded)
            return Array.Empty<LspLocation>();

        var (path, line, character) = PositionOf(@params);
        var ranges = await _service.FindDefinitionsAsync(path, line, character);
        return ranges.Select(ToLocation).ToArray();
    });

    [JsonRpcMethod("textDocument/references", UseSingleObjectParameterDeserialization = true)]
    public Task<LspLocation[]> References(JsonElement @params) => _queue.EnqueueAsync(async () =>
    {
        if (_state != SolutionState.Loaded)
            return Array.Empty<LspLocation>();

        var (path, line, character) = PositionOf(@params);
        var includeDeclaration = @params.TryGetProperty("context", out var context)
            && context.TryGetProperty("includeDeclaration", out var flag)
            && flag.ValueKind == JsonValueKind.True;
        var ranges = await _service.FindReferenceRangesAsync(path, line, character, includeDeclaration);
        return ranges.Select(ToLocation).ToArray();
    });

    private async Task LoadInBackgroundAsync(string solutionPath)
    {
        try
        {
            try
            {
                Console.Error.WriteLine($"[{ServerName}] Loading {solutionPath}");
                await _service.LoadSolutionAsync(solutionPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{ServerName}] Solution load failed: {ex}");
            }

            // Back on the queue: switch state, replay the text of documents opened during the load,
            // then publish their diagnostics. The queue rejects the step once the server is stopping.
            await _queue.EnqueueAsync(async () =>
            {
                _state = _service.IsSolutionLoaded ? SolutionState.Loaded : SolutionState.None;
                foreach (var document in _documents.All.ToList())
                    await ApplyTextAsync(document.Path, document.Text);
                await PublishOpenDocumentsAsync();
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{ServerName}] Post-load step skipped: {ex.Message}");
        }
        finally
        {
            _solutionLoaded.TrySetResult();
        }
    }

    private Task ApplyTextAsync(string path, string text) =>
        _state == SolutionState.Loaded ? _service.SetDocumentTextAsync(path, text) : Task.CompletedTask;

    // During the load nothing is published: an early empty list would only be replaced moments
    // later, and the post-load pass publishes every open document.
    private async Task PublishOpenDocumentsAsync()
    {
        if (_state is SolutionState.NotStarted or SolutionState.Loading)
            return;

        foreach (var document in _documents.All.ToList())
        {
            var diagnostics = _state == SolutionState.Loaded
                ? (await _service.GetDocumentDiagnosticsAsync(document.Path)).Select(ToLspDiagnostic).ToList()
                : [];
            await PublishAsync(document.Uri, diagnostics);
        }
    }

    private Task PublishAsync(string uri, IReadOnlyList<LspDiagnostic> diagnostics) =>
        _rpc!.NotifyWithParameterObjectAsync(PublishDiagnosticsMethod, new PublishDiagnosticsParams(uri, diagnostics));

    private static async Task<string?> ReadDiskTextAsync(string path) =>
        File.Exists(path) ? await File.ReadAllTextAsync(path) : null;

    private static string PathOf(JsonElement @params) =>
        FileUri.ToLocalPath(@params.GetProperty("textDocument").GetProperty("uri").GetString()!);

    private static (string Path, int Line, int Character) PositionOf(JsonElement @params)
    {
        var position = @params.GetProperty("position");
        return (PathOf(@params), position.GetProperty("line").GetInt32(), position.GetProperty("character").GetInt32());
    }

    private static string? WorkspaceRootOf(JsonElement @params)
    {
        string? uri = null;
        if (@params.TryGetProperty("rootUri", out var rootUri) && rootUri.ValueKind == JsonValueKind.String)
            uri = rootUri.GetString();
        else if (@params.TryGetProperty("workspaceFolders", out var folders)
            && folders.ValueKind == JsonValueKind.Array
            && folders.GetArrayLength() > 0)
            uri = folders[0].GetProperty("uri").GetString();

        try
        {
            return uri is null ? null : FileUri.ToLocalPath(uri);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static LspLocation ToLocation(EditorRange range) =>
        new(FileUri.FromLocalPath(range.FilePath), ToLspRange(range));

    private static LspRange ToLspRange(EditorRange range) =>
        new(new LspPosition(range.StartLine, range.StartCharacter), new LspPosition(range.EndLine, range.EndCharacter));

    private static LspDiagnostic ToLspDiagnostic(EditorDiagnostic diagnostic) =>
        new(
            ToLspRange(diagnostic.Range),
            diagnostic.Level switch
            {
                EditorDiagnosticLevel.Error => 1,
                EditorDiagnosticLevel.Warning => 2,
                _ => 3,
            },
            ServerName,
            diagnostic.Message,
            diagnostic.Code);
}
