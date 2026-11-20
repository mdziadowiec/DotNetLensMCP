namespace DotNetLensMcp;

/// <summary>
/// The reason a tool call failed in the daemon. The front-end maps it back to the exception type
/// that an in-process call would have thrown.
/// </summary>
public enum ToolFailure
{
    None,
    FileNotFound,
    InvalidArguments,
    Timeout,
    Other,
}

/// <summary>
/// The outcome of one tool call made through the daemon.
/// </summary>
/// <param name="ResultJson">The JSON of the tool result, or <c>null</c> when the call failed.</param>
/// <param name="Failure">The failure kind, or <see cref="ToolFailure.None"/> on success.</param>
/// <param name="Message">The original exception message when the call failed.</param>
public sealed record ToolCallResult(string? ResultJson, ToolFailure Failure = ToolFailure.None, string? Message = null);

/// <summary>
/// Where a daemon is in loading its solution.
/// </summary>
public enum DaemonLoadState
{
    Loading,
    Loaded,
    Failed,
}

/// <summary>
/// What a daemon reports about itself when a client connects.
/// </summary>
/// <param name="ContractVersion">The <see cref="PipeNames.ContractVersion"/> the daemon was built with.</param>
/// <param name="ServerVersion">The <see cref="PipeNames.ServerVersion"/> of the daemon build.</param>
/// <param name="SolutionPath">The full path of the solution the daemon serves.</param>
/// <param name="ProcessId">The operating-system process ID of the daemon.</param>
/// <param name="State">The state of the initial solution load.</param>
public sealed record DaemonInfo(
    int ContractVersion,
    string ServerVersion,
    string SolutionPath,
    int ProcessId,
    DaemonLoadState State);
