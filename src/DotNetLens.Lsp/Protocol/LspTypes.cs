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

internal sealed record ServerCapabilities(TextDocumentSyncOptions TextDocumentSync, bool DefinitionProvider, bool ReferencesProvider);

internal sealed record ServerInfo(string Name, string Version);

internal sealed record InitializeResult(ServerCapabilities Capabilities, ServerInfo ServerInfo);
