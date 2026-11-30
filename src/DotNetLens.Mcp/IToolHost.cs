namespace DotNetLensMcp;

/// <summary>
/// Runs the MCP tool calls of one front-end, either in this process or on a shared daemon.
/// </summary>
internal interface IToolHost : IDisposable
{
    /// <summary>
    /// Runs one tool.
    /// </summary>
    /// <param name="name">The normalized tool name, for example <c>roslyn_find_references</c>.</param>
    /// <param name="arguments">The tool arguments.</param>
    /// <returns>The tool result, which the MCP server serializes into the response text.</returns>
    /// <exception cref="FileNotFoundException">A file the tool needs does not exist.</exception>
    /// <exception cref="ToolArgumentException">The arguments are missing or invalid.</exception>
    /// <param name="ct">Cancels the call; work the tool has already done stays done.</param>
    /// <exception cref="OperationCanceledException">
    /// The tool ran out of time (<c>ROSLYN_TIMEOUT_SECONDS</c>), or <paramref name="ct"/> was canceled.
    /// </exception>
    Task<object> CallToolAsync(string name, ToolArguments arguments, CancellationToken ct = default);
}
