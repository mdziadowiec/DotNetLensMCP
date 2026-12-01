using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace DotNetLensMcp;

public class McpServer : IDisposable
{
    private const string ProtocolVersion = "2024-11-05";
    private static readonly string ServerVersion = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// How to use the server, sent in the <c>initialize</c> reply. Clients such as Claude Code add it
    /// to the model's system prompt in every session, so it stays short. Without it, an evaluation
    /// on a large solution found the tools used in about half of the sessions that would gain from them.
    /// </summary>
    internal const string ServerInstructions =
        "DotNetLens answers questions about C# and VB.NET code with the Roslyn compiler. " +
        "To find the callers, references or implementations of a symbol, a type's hierarchy, or to rename a symbol across files, " +
        "prefer its roslyn_* tools over text search: they tell apart symbols that share a name and cover both languages. " +
        "Start with roslyn_health_check, and call roslyn_load_solution if the status is not Ready. " +
        "Lines and columns are zero-based; roslyn_search_symbols gives the position of a symbol you know by name. " +
        "After you change files with other tools, call roslyn_sync_documents with their paths before the next query. " +
        "Run roslyn_rename_symbol with preview=true first, then with preview=false to write the files.";

    private static readonly string[] LogLevels = { "Debug", "Information", "Warning", "Error" };

    private readonly IToolHost _host;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly string _logLevel;

    // The DOTNET_SOLUTION_PATH auto-load; tool calls wait for it, initialize and tools/list do not.
    private Task _autoLoad = Task.CompletedTask;

    // The tool calls that have been read and not yet answered, by request id, so that
    // notifications/cancelled can cancel them. Added by the reader, removed by the worker.
    private readonly ConcurrentDictionary<RequestId, CancellationTokenSource> _openCalls = new();

    /// <summary>
    /// Creates a server that runs every tool call in this process.
    /// </summary>
    public McpServer()
        : this(new InProcessToolHost(new RoslynService()))
    {
    }

    /// <summary>
    /// Creates a server that runs tool calls on <paramref name="host"/> and disposes it.
    /// </summary>
    internal McpServer(IToolHost host)
    {
        _host = host;
        _logLevel = Environment.GetEnvironmentVariable("ROSLYN_LOG_LEVEL") ?? "Information";
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
            Converters = { new RequestId.Converter() }
        };
    }

    /// <summary>
    /// Serves MCP over this process's stdin and stdout until stdin closes.
    /// </summary>
    public Task RunAsync() => RunAsync(Console.In, Console.Out);

    /// <summary>
    /// Serves MCP: reads one JSON-RPC message per line from <paramref name="reader"/> and writes the
    /// responses to <paramref name="writer"/>, until the reader ends.
    /// </summary>
    /// <remarks>
    /// One worker handles the messages one at a time, in arrival order, while this loop keeps
    /// reading, so a <c>notifications/cancelled</c> reaches the server during a long tool call.
    /// It cancels the call with that request id: a call that has not started is skipped, a running
    /// one stops at its next cancellation check, and neither gets a response, as the MCP
    /// specification asks.
    /// </remarks>
    internal async Task RunAsync(TextReader reader, TextWriter writer)
    {
        await LogAsync("Information", "Roslyn MCP Server starting...");

        // Auto-load solution from environment variable (a file, or a directory holding one)
        var configuredPath = Environment.GetEnvironmentVariable("DOTNET_SOLUTION_PATH");
        if (!string.IsNullOrEmpty(configuredPath))
            StartAutoLoad(configuredPath);

        var messages = Channel.CreateUnbounded<ReceivedMessage>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var worker = Task.Run(() => AnswerMessagesAsync(messages.Reader, writer));
        try
        {
            while (true)
            {
                try
                {
                    var line = await reader.ReadLineAsync();
                    if (line == null)
                    {
                        await LogAsync("Information", "Received EOF on stdin, shutting down");
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    await LogAsync("Debug", $"Received request: {line}");
                    if (Receive(line) is { } message)
                        messages.Writer.TryWrite(message);
                }
                catch (Exception ex)
                {
                    await LogAsync("Error", $"Error in main loop: {ex}");
                }
            }
        }
        finally
        {
            // The messages read before stdin closed are still answered.
            messages.Writer.TryComplete();
            await worker;
        }
    }

    /// <summary>
    /// A message read from the client, with the id and cancellation of a tool call.
    /// </summary>
    private sealed record ReceivedMessage(string Line, RequestId? CallId, CancellationToken Cancellation);

    /// <summary>
    /// Acts on a <c>notifications/cancelled</c> at once, and registers a tool call so that one can cancel it.
    /// </summary>
    /// <returns>The message to answer, or <see langword="null"/> for a cancellation, which needs no answer.</returns>
    private ReceivedMessage? Receive(string line)
    {
        JsonRpcRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<JsonRpcRequest>(line, _jsonOptions);
        }
        catch (JsonException)
        {
            // HandleRequestAsync answers with the parse error.
            return new ReceivedMessage(line, null, CancellationToken.None);
        }

        if (request?.Method == "notifications/cancelled")
        {
            if (CanceledRequestId(request.Params) is { } id && _openCalls.TryGetValue(id, out var call))
            {
                _ = LogAsync("Information", $"The client canceled tool call {id}");
                call.Cancel();
            }

            return null;
        }

        // A second call with the id of a call still open cannot be canceled on its own.
        var source = new CancellationTokenSource();
        return request is { Method: "tools/call", Id: { } callId } && _openCalls.TryAdd(callId, source)
            ? new ReceivedMessage(line, callId, source.Token)
            : new ReceivedMessage(line, null, CancellationToken.None);
    }

    private RequestId? CanceledRequestId(JsonNode? parameters)
    {
        try
        {
            return parameters?["requestId"]?.Deserialize<RequestId>(_jsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task AnswerMessagesAsync(ChannelReader<ReceivedMessage> messages, TextWriter writer)
    {
        await foreach (var message in messages.ReadAllAsync())
        {
            try
            {
                // A call canceled while it waited is skipped; one canceled while it ran is not answered.
                var response = message.Cancellation.IsCancellationRequested
                    ? null
                    : await HandleRequestAsync(message.Line, message.Cancellation);
                if (response != null && !message.Cancellation.IsCancellationRequested)
                {
                    var responseJson = JsonSerializer.Serialize(response, _jsonOptions);
                    await writer.WriteLineAsync(responseJson);
                    await writer.FlushAsync();

                    await LogAsync("Debug", $"Sent response: {responseJson}");
                }
            }
            catch (Exception ex)
            {
                await LogAsync("Error", $"Error in main loop: {ex}");
            }
            finally
            {
                // The source is not disposed: the reader can still be canceling it, and it holds no timer.
                if (message.CallId is { } id)
                    _openCalls.TryRemove(id, out _);
            }
        }
    }

    /// <summary>
    /// Starts the auto-load of <paramref name="configuredPath"/> without waiting for it.
    /// </summary>
    /// <remarks>
    /// A large solution takes minutes to load, longer than an MCP client waits for its
    /// <c>initialize</c> answer, so the server answers requests meanwhile. Each tool call waits for
    /// the load first, so it runs on the loaded solution, as before.
    /// </remarks>
    internal void StartAutoLoad(string configuredPath) => _autoLoad = Task.Run(() => AutoLoadSolutionAsync(configuredPath));

    /// <summary>
    /// Loads the solution that <c>DOTNET_SOLUTION_PATH</c> names, and logs a failure instead of throwing it.
    /// </summary>
    /// <param name="configuredPath">The value of <c>DOTNET_SOLUTION_PATH</c>: a solution file, or a directory holding one.</param>
    internal async Task AutoLoadSolutionAsync(string configuredPath)
    {
        try
        {
            var solutionPath = SolutionLocator.Find(null, configuredPath, null);
            if (solutionPath != null)
            {
                await LogAsync("Information", $"Auto-loading solution: {solutionPath}");
                await _host.CallToolAsync(
                    "roslyn_load_solution",
                    new ToolArguments(new JsonObject { ["solutionPath"] = solutionPath }) { IsAutoLoad = true });
            }
        }
        catch (Exception ex)
        {
            await LogAsync("Warning", $"Failed to auto-load solution: {ex.Message}");
        }
    }

    /// <summary>
    /// Handles one JSON-RPC message.
    /// </summary>
    /// <param name="ct">Cancels a tool call; the call then has no response.</param>
    /// <returns>The response, or <see langword="null"/> for a notification or a canceled tool call.</returns>
    internal async Task<object?> HandleRequestAsync(string requestJson, CancellationToken ct = default)
    {
        try
        {
            var request = JsonSerializer.Deserialize<JsonRpcRequest>(requestJson, _jsonOptions);
            if (request == null)
            {
                return JsonRpc.CreateErrorResponse(null, JsonRpc.ErrorCodes.ParseError, "Parse error");
            }

            var id = request.Id;
            var method = request.Method;
            var paramsNode = request.Params;

            if (string.IsNullOrEmpty(method))
            {
                return JsonRpc.CreateErrorResponse(id, JsonRpc.ErrorCodes.InvalidRequest, "Invalid Request: missing method");
            }

            // Notifications have no id and require no response
            if (id == null && method.StartsWith("notifications/"))
            {
                await LogAsync("Debug", $"Received notification: {method}");
                return null;
            }

            return method switch
            {
                "initialize" => await HandleInitializeAsync(id),
                "tools/list" => await HandleListToolsAsync(id),
                "tools/call" => await HandleToolCallAsync(id, paramsNode, ct),
                _ => JsonRpc.CreateErrorResponse(id, JsonRpc.ErrorCodes.MethodNotFound, $"Method not found: {method}")
            };
        }
        catch (JsonException ex)
        {
            await LogAsync("Error", $"Error parsing request: {ex}");
            return JsonRpc.CreateErrorResponse(null, JsonRpc.ErrorCodes.ParseError, "Parse error");
        }
        catch (Exception ex)
        {
            await LogAsync("Error", $"Error handling request: {ex}");
            return JsonRpc.CreateErrorResponse(null, JsonRpc.ErrorCodes.InternalError, $"Internal error: {ex.Message}");
        }
    }

    private Task<object> HandleInitializeAsync(RequestId? id)
    {
        var response = JsonRpc.CreateSuccessResponse(id, new
        {
            protocolVersion = ProtocolVersion,
            capabilities = new
            {
                tools = new { }
            },
            serverInfo = new
            {
                name = "DotNetLensMcp",
                version = ServerVersion
            },
            instructions = ServerInstructions
        });
        return Task.FromResult((object)response);
    }

    private Task<object> HandleListToolsAsync(RequestId? id)
    {
        var tools = ToolCatalog.GetTools();
        return Task.FromResult((object)JsonRpc.CreateSuccessResponse(id, new { tools }));
    }

    private async Task<object?> HandleToolCallAsync(RequestId? id, JsonNode? paramsNode, CancellationToken ct)
    {
        try
        {
            var paramsObject = GetToolCallParamsObject(paramsNode);
            var toolCallParams = new ToolArguments(paramsObject);
            var name = McpToolNames.Normalize(toolCallParams.OptionalString("name"));
            var arguments = toolCallParams.OptionalObject("arguments");

            if (string.IsNullOrEmpty(name))
            {
                return JsonRpc.CreateErrorResponse(id, JsonRpc.ErrorCodes.InvalidParams, "Invalid params: missing tool name");
            }

            var toolArguments = new ToolArguments(arguments);

            await _autoLoad.WaitAsync(ct);
            var result = await _host.CallToolAsync(name, toolArguments, ct);

            // Wrap result in MCP content format
            var mpcResult = new
            {
                content = new[]
                {
                    new
                    {
                        type = "text",
                        text = JsonSerializer.Serialize(result, _jsonOptions)
                    }
                }
            };

            return JsonRpc.CreateSuccessResponse(id, mpcResult);
        }
        catch (FileNotFoundException ex)
        {
            await LogAsync("Error", $"File not found: {ex.Message}");
            return JsonRpc.CreateErrorResponse(id, JsonRpc.ErrorCodes.InvalidParams, $"File not found: {ex.Message}");
        }
        catch (ToolArgumentException ex)
        {
            await LogAsync("Warning", $"Invalid tool arguments: {ex.Message}");
            return JsonRpc.CreateErrorResponse(id, JsonRpc.ErrorCodes.InvalidParams, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            var timeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable("ROSLYN_TIMEOUT_SECONDS"), out var t) ? t : 30;
            await LogAsync("Warning", $"Tool call timed out after {timeoutSeconds}s");
            var timeoutResult = new
            {
                success = false,
                error = new
                {
                    Code = ErrorCodes.Timeout,
                    Message = $"Operation timed out after {timeoutSeconds}s (ROSLYN_TIMEOUT_SECONDS)",
                    Hint = "Increase ROSLYN_TIMEOUT_SECONDS or narrow the scope of the operation"
                }
            };
            var mpcResult = new
            {
                content = new[]
                {
                    new
                    {
                        type = "text",
                        text = System.Text.Json.JsonSerializer.Serialize(timeoutResult, _jsonOptions)
                    }
                }
            };
            return JsonRpc.CreateSuccessResponse(id, mpcResult);
        }
        catch (Exception ex)
        {
            await LogAsync("Error", $"Error executing tool: {ex}");
            return JsonRpc.CreateErrorResponse(id, JsonRpc.ErrorCodes.InternalError, $"Internal error: {ex.Message}");
        }
    }

    private static JsonObject? GetToolCallParamsObject(JsonNode? paramsNode)
    {
        try
        {
            return paramsNode?.AsObject();
        }
        catch (InvalidOperationException ex)
        {
            throw ToolArgumentException.Invalid("params", typeof(JsonObject), ex);
        }
    }

    private async Task LogAsync(string level, string message)
    {
        if (ShouldLog(level))
        {
            await Console.Error.WriteLineAsync($"[{DateTime.Now:HH:mm:ss}] [{level}] {message}");
        }
    }

    private bool ShouldLog(string messageLevel)
    {
        var messageIndex = Array.IndexOf(LogLevels, messageLevel);
        var configuredIndex = Array.IndexOf(LogLevels, _logLevel);
        return messageIndex >= configuredIndex;
    }

    /// <inheritdoc/>
    public void Dispose() => _host.Dispose();
}
