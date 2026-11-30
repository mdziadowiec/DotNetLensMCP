using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace DotNetLensMcp;

// Typed, protocol-neutral queries for editor front-ends (the LSP server). Unlike the MCP-shaped
// methods, these return plain records and report "nothing here" as an empty result, never as an
// error object or an exception.
public partial class RoslynService
{
    /// <summary>
    /// Gets a value indicating whether a solution is loaded.
    /// </summary>
    public bool IsSolutionLoaded => _solution != null;

    /// <summary>
    /// Gets the current solution snapshot, or <see langword="null"/> when none is loaded. Every edit
    /// replaces it, so a changed reference means the workspace changed.
    /// </summary>
    public Solution? CurrentSolution => _solution;

    /// <summary>
    /// Replaces the in-memory text of every document whose path is <paramref name="filePath"/>.
    /// </summary>
    /// <returns><see langword="false"/> when no solution is loaded or no document has that path.</returns>
    public Task<bool> SetDocumentTextAsync(string filePath, string text)
    {
        if (_solution == null)
            return Task.FromResult(false);

        var fullPath = Path.GetFullPath(filePath);
        var documentIds = _solution.Projects
            .SelectMany(p => p.Documents)
            .Where(d => d.FilePath != null && string.Equals(Path.GetFullPath(d.FilePath), fullPath, PathComparison))
            .Select(d => d.Id)
            .ToList();
        if (documentIds.Count == 0)
            return Task.FromResult(false);

        // A linked file backs one document per project; update all of them, as SyncDocumentsAsync does.
        var sourceText = SourceText.From(text, Encoding.UTF8);
        foreach (var id in documentIds)
            _solution = _solution.WithDocumentText(id, sourceText);

        _documentCache.Clear();
        _compilationCache.Clear();
        return Task.FromResult(true);
    }

    /// <summary>
    /// Gets the compiler diagnostics for one document, excluding hidden ones.
    /// </summary>
    /// <returns>An empty list when no solution is loaded or the file is not in the solution.</returns>
    public async Task<IReadOnlyList<EditorDiagnostic>> GetDocumentDiagnosticsAsync(string filePath, CancellationToken ct = default)
    {
        var document = await TryGetEditorDocumentAsync(filePath);
        if (document == null)
            return [];

        var semanticModel = await document.GetSemanticModelAsync(ct);
        if (semanticModel == null)
            return [];

        return semanticModel.GetDiagnostics(cancellationToken: ct)
            .Where(d => d.Severity != DiagnosticSeverity.Hidden && d.Location.IsInSource)
            .Select(d => new EditorDiagnostic(
                ToEditorRange(d.Location),
                d.Severity switch
                {
                    DiagnosticSeverity.Error => EditorDiagnosticLevel.Error,
                    DiagnosticSeverity.Warning => EditorDiagnosticLevel.Warning,
                    _ => EditorDiagnosticLevel.Info,
                },
                d.Id,
                d.GetMessage()))
            .ToList();
    }

    /// <summary>
    /// Finds the in-source declarations of the symbol at a position.
    /// </summary>
    /// <returns>
    /// One range per in-source declaration (several for partial types); empty when the file is unknown,
    /// the position is out of range or not on a token, or the symbol is defined only in metadata.
    /// </returns>
    public async Task<IReadOnlyList<EditorRange>> FindDefinitionsAsync(string filePath, int line, int character, CancellationToken ct = default)
    {
        var symbol = await TryResolveEditorSymbolAsync(filePath, line, character, ct);
        if (symbol == null)
            return [];

        return (await GetSourceLocationsAsync(symbol, ct)).Select(ToEditorRange).ToList();
    }

    /// <summary>
    /// Finds the in-source references to the symbol at a position.
    /// </summary>
    /// <param name="includeDeclaration">Whether to include the symbol's own declarations.</param>
    /// <returns>Reference ranges ordered by file and position; empty when no symbol is found.</returns>
    public async Task<IReadOnlyList<EditorRange>> FindReferenceRangesAsync(
        string filePath, int line, int character, bool includeDeclaration, CancellationToken ct = default)
    {
        var symbol = await TryResolveEditorSymbolAsync(filePath, line, character, ct);
        if (symbol == null)
            return [];

        using var timeout = CreateTimeoutCts();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var references = await SymbolFinder.FindReferencesAsync(symbol, _solution!, linked.Token);

        var locations = references
            .SelectMany(r => r.Locations)
            .Where(l => l.Location.IsInSource)
            .Select(l => l.Location);
        if (includeDeclaration)
            locations = locations.Concat(await GetSourceLocationsAsync(symbol, linked.Token));

        return locations
            .Select(ToEditorRange)
            .Distinct()
            .OrderBy(r => r.FilePath, StringComparer.Ordinal)
            .ThenBy(r => r.StartLine)
            .ThenBy(r => r.StartCharacter)
            .ToList();
    }

    private async Task<Document?> TryGetEditorDocumentAsync(string filePath)
    {
        if (_solution == null)
            return null;

        try
        {
            return await GetDocumentAsync(filePath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private async Task<ISymbol?> TryResolveEditorSymbolAsync(string filePath, int line, int character, CancellationToken ct)
    {
        var document = await TryGetEditorDocumentAsync(filePath);
        if (document == null)
            return null;

        var syntaxTree = await document.GetSyntaxTreeAsync(ct);
        var semanticModel = await document.GetSemanticModelAsync(ct);
        if (syntaxTree == null || semanticModel == null || ValidateLineColumn(syntaxTree, filePath, line, character) != null)
            return null;

        // FindToken also returns the token that owns surrounding trivia, so a position on a blank
        // line would resolve to the next declaration. Only positions on a token, or just after its
        // last character (where editors put the caret), count.
        var position = GetPosition(syntaxTree, line, character);
        var token = (await syntaxTree.GetRootAsync(ct)).FindToken(position);
        if (position < token.Span.Start || position > token.Span.End)
            return null;

        var (symbol, _) = ResolveSymbolAtPosition(
            new DocumentAnalysisContext(document, semanticModel, syntaxTree), filePath, line, character);
        return symbol;
    }

    private static EditorRange ToEditorRange(Location location)
    {
        var span = location.GetLineSpan();
        return new EditorRange(
            span.Path,
            span.StartLinePosition.Line,
            span.StartLinePosition.Character,
            span.EndLinePosition.Line,
            span.EndLinePosition.Character);
    }
}
