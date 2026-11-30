namespace DotNetLensMcp;

/// <summary>
/// The calls a front-end makes on the daemon of one solution.
/// </summary>
/// <remarks>
/// Tool calls are generic: the daemon runs the same tool handler as an in-process server. The typed
/// members cover only what the editor front-end needs. Lines and characters are 0-based.
/// Tool calls and the editor reads take a <see cref="CancellationToken"/>, so a client that gives up
/// frees the daemon's queue. The calls that change editor buffers or reload do not, because later
/// calls depend on them having run.
/// </remarks>
public interface IDaemonService
{
    /// <summary>
    /// Returns what the daemon knows about itself and its solution.
    /// </summary>
    Task<DaemonInfo> GetInfoAsync();

    /// <summary>
    /// Waits for the initial solution load and returns the JSON of its tool response.
    /// </summary>
    Task<string> WaitForInitialLoadAsync();

    /// <summary>
    /// Reloads the same solution and returns the JSON of its tool response.
    /// </summary>
    /// <remarks>
    /// The reload drops the text every client set with <see cref="SetDocumentTextAsync"/>, and then
    /// sends <see cref="IDaemonEvents.DocumentsReset"/> to every client.
    /// </remarks>
    Task<string> ReloadAsync();

    /// <summary>
    /// Runs one tool and returns its result or the kind of failure.
    /// </summary>
    /// <param name="name">The tool name, for example <c>roslyn_find_references</c>.</param>
    /// <param name="argumentsJson">The tool arguments as a JSON object, or <c>null</c> for none.</param>
    /// <param name="cancellationToken">
    /// Cancels the call. A call that has not started on the daemon is skipped; a running one stops at
    /// its next cancellation check, so work it has already done stays done.
    /// </param>
    Task<ToolCallResult> CallToolAsync(string name, string? argumentsJson, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the text of an open document with an unsaved editor buffer.
    /// </summary>
    /// <returns><c>true</c> when the file belongs to the loaded solution.</returns>
    Task<bool> SetDocumentTextAsync(string filePath, string text);

    /// <summary>
    /// Discards an unsaved buffer by reading the document text from disk again.
    /// </summary>
    /// <returns><c>true</c> when the file belongs to the loaded solution.</returns>
    Task<bool> RestoreDocumentFromDiskAsync(string filePath);

    /// <summary>
    /// Returns the compiler diagnostics of one document.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the call. A call that has not started on the daemon is skipped; a running one stops at
    /// its next cancellation check, so work it has already done stays done.
    /// </param>
    Task<IReadOnlyList<EditorDiagnostic>> GetDocumentDiagnosticsAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the declaration ranges of the symbol at a position.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the call. A call that has not started on the daemon is skipped; a running one stops at
    /// its next cancellation check, so work it has already done stays done.
    /// </param>
    Task<IReadOnlyList<EditorRange>> FindDefinitionsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the reference ranges of the symbol at a position.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the call. A call that has not started on the daemon is skipped; a running one stops at
    /// its next cancellation check, so work it has already done stays done.
    /// </param>
    Task<IReadOnlyList<EditorRange>> FindReferenceRangesAsync(
        string filePath, int line, int character, bool includeDeclaration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the declaration and documentation summary of the symbol at a position, or
    /// <see langword="null"/> when there is none.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call, as for <see cref="FindDefinitionsAsync"/>.</param>
    Task<EditorHover?> GetHoverAsync(string filePath, int line, int character, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the namespaces, types and members declared in one document, nested as in the source.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call, as for <see cref="FindDefinitionsAsync"/>.</param>
    Task<IReadOnlyList<EditorSymbol>> GetDocumentSymbolsAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the types and members in the solution whose names match <paramref name="query"/>.
    /// </summary>
    /// <param name="query">A name or part of one; matching ignores case. An empty query finds nothing.</param>
    /// <param name="cancellationToken">Cancels the call, as for <see cref="FindDefinitionsAsync"/>.</param>
    Task<IReadOnlyList<EditorSymbolLocation>> FindWorkspaceSymbolsAsync(string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the in-source implementations of the symbol at a position: the types that implement
    /// an interface or derive from a class, and the members that implement or override a member.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call, as for <see cref="FindDefinitionsAsync"/>.</param>
    Task<IReadOnlyList<EditorRange>> FindImplementationRangesAsync(string filePath, int line, int character, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the call hierarchy item of the method, constructor, property or event at a position,
    /// which can be a declaration or a use; empty for any other symbol or one declared outside the solution.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call, as for <see cref="FindDefinitionsAsync"/>.</param>
    Task<IReadOnlyList<EditorCallHierarchyItem>> PrepareCallHierarchyAsync(string filePath, int line, int character, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the in-source members that call the member at a position, with their call sites.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call, as for <see cref="FindDefinitionsAsync"/>.</param>
    Task<IReadOnlyList<EditorCall>> GetIncomingCallsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the in-source methods, constructors, properties and events that the member at a
    /// position calls, with the call sites in its body.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call, as for <see cref="FindDefinitionsAsync"/>.</param>
    Task<IReadOnlyList<EditorCall>> GetOutgoingCallsAsync(string filePath, int line, int character, CancellationToken cancellationToken = default);
}

/// <summary>
/// The notifications the daemon sends to its connected clients.
/// </summary>
public interface IDaemonEvents
{
    /// <summary>
    /// Tells a client that the workspace changed, so cached results are out of date. Sent as the
    /// notification <c>workspaceChanged</c> to every client except the one whose call made the change.
    /// </summary>
    /// <remarks>
    /// A client only reads the workspace again; it does not send its own buffers in answer, so two
    /// editor clients cannot set off each other's notifications.
    /// </remarks>
    void WorkspaceChanged();

    /// <summary>
    /// Tells a client that a reload dropped the text it set with
    /// <see cref="IDaemonService.SetDocumentTextAsync"/>, so the workspace now holds the disk text of
    /// those documents. Sent as the notification <c>documentsReset</c> to every client, including the
    /// one that asked for the reload, after a reload through <see cref="IDaemonService.ReloadAsync"/>
    /// or the <c>roslyn_load_solution</c> tool.
    /// </summary>
    /// <remarks>
    /// An editor client sends the text of its open documents again.
    /// </remarks>
    void DocumentsReset();
}
