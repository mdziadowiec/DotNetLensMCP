namespace DotNetLensLsp.Protocol;

// Minimal LSP 3.17 shapes, serialized in camelCase. Only what this server sends is modelled;
// incoming parameters are read as JsonElement so unknown fields never break deserialization.

internal sealed record LspPosition(int Line, int Character);

internal sealed record LspRange(LspPosition Start, LspPosition End);

internal sealed record LspLocation(string Uri, LspRange Range);

internal sealed record LspDiagnostic(LspRange Range, int Severity, string Source, string Message, string? Code = null);

internal sealed record PublishDiagnosticsParams(string Uri, IReadOnlyList<LspDiagnostic> Diagnostics);

internal sealed record SaveOptions(bool IncludeText);

internal sealed record TextDocumentSyncOptions(bool OpenClose, int Change, SaveOptions Save);

internal sealed record ServerCapabilities(
    TextDocumentSyncOptions TextDocumentSync,
    bool DefinitionProvider,
    bool ReferencesProvider,
    bool HoverProvider,
    bool DocumentSymbolProvider,
    bool WorkspaceSymbolProvider,
    bool ImplementationProvider,
    bool CallHierarchyProvider);

internal sealed record ServerInfo(string Name, string Version);

internal sealed record InitializeResult(ServerCapabilities Capabilities, ServerInfo ServerInfo);

internal sealed record MarkupContent(string Kind, string Value);

internal sealed record LspHover(MarkupContent Contents, LspRange Range);

internal sealed record DocumentSymbol(
    string Name,
    string? Detail,
    int Kind,
    LspRange Range,
    LspRange SelectionRange,
    IReadOnlyList<DocumentSymbol> Children);

internal sealed record SymbolInformation(string Name, int Kind, LspLocation Location, string? ContainerName);

internal sealed record CallHierarchyItem(string Name, int Kind, string? Detail, string Uri, LspRange Range, LspRange SelectionRange);

internal sealed record CallHierarchyIncomingCall(CallHierarchyItem From, IReadOnlyList<LspRange> FromRanges);

internal sealed record CallHierarchyOutgoingCall(CallHierarchyItem To, IReadOnlyList<LspRange> FromRanges);
