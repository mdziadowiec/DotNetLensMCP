namespace DotNetLensMcp;

/// <summary>
/// Runs tool calls on a Roslyn workspace in this process.
/// </summary>
internal sealed class InProcessToolHost : IToolHost
{
    private readonly RoslynService _service;
    private readonly McpToolCallHandler _handler;

    /// <summary>
    /// Creates a host that owns <paramref name="service"/> and disposes it.
    /// </summary>
    public InProcessToolHost(RoslynService service)
    {
        _service = service;
        _handler = new McpToolCallHandler(service);
    }

    public Task<object> CallToolAsync(string name, ToolArguments arguments) => _handler.HandleAsync(name, arguments);

    public void Dispose() => _service.Dispose();
}
