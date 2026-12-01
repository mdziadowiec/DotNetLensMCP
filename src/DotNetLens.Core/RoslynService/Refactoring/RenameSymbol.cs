using Microsoft.CodeAnalysis;

namespace DotNetLensMcp;

public partial class RoslynService
{
    public async Task<object> RenameSymbolAsync(
        string filePath,
        int line,
        int column,
        string newName,
        bool preview,
        int? maxFiles = null,
        string? verbosity = null)
    {
        EnsureSolutionLoaded();

        var maxFilesToShow = maxFiles ?? 20; // Default to 20 files to prevent huge outputs
        var verbosityLevel = verbosity?.ToLower() ?? "summary"; // Default to summary to prevent token explosions

        var (context, contextError) = await GetDocumentAnalysisContextAsync(filePath, line, column);
        if (contextError != null)
            return contextError;

        var position = GetPosition(context!.SyntaxTree, line, column);

        // Try to find symbol with improved logic and tolerance
        var (symbol, debugInfo) = TryFindSymbolForRename(
            context.SyntaxTree,
            context.SemanticModel,
            position,
            line,
            column);

        if (symbol == null)
        {
            return CreateErrorResponse(
                ErrorCodes.SymbolNotFound,
                "No symbol found at position",
                hint: "Ensure cursor is on a symbol name (class, method, variable, etc.). Try adjusting the column position by ±1.",
                context: new { line, column, debug = debugInfo }
            );
        }

        // Validate new name
        if (string.IsNullOrWhiteSpace(newName))
        {
            return CreateErrorResponse(
                ErrorCodes.InvalidParameter,
                "New name cannot be empty",
                context: new { newName }
            );
        }

        // A symbol declared in a project of the other language is metadata here. Renaming its
        // declaration also renames the references in this language.
        symbol = await ToSourceDefinitionAsync(symbol);

        // Check if symbol can be renamed (not extern, not from metadata)
        if (symbol.Locations.All(loc => !loc.IsInSource))
        {
            return CreateErrorResponse(
                ErrorCodes.AnalysisFailed,
                "Cannot rename symbol",
                hint: "Symbol is defined in metadata (external library), not in source code",
                context: new { symbolName = symbol.Name }
            );
        }

        // Perform rename
        var renameOptions = new Microsoft.CodeAnalysis.Rename.SymbolRenameOptions();
        var newSolution = await Microsoft.CodeAnalysis.Rename.Renamer.RenameSymbolAsync(
            _solution!,
            symbol,
            renameOptions,
            newName);

        // Get all changes
        var changes = new List<object>();
        var solutionChanges = newSolution.GetChanges(_solution!);

        var totalFiles = 0;
        var totalChanges = 0;

        // A file compiled in several projects, such as each target of a multi-target project, is
        // one changed document per project, with the same edits.
        var seenFiles = new HashSet<string>(PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        var fileWrites = new List<FileWrite>();
        var addsOrRemovesDocuments = false;

        foreach (var projectChanges in solutionChanges.GetProjectChanges())
        {
            addsOrRemovesDocuments |= projectChanges.GetAddedDocuments().Any() || projectChanges.GetRemovedDocuments().Any();

            foreach (var changedDocumentId in projectChanges.GetChangedDocuments())
            {

                var oldDocument = _solution!.GetDocument(changedDocumentId);
                var newDocument = newSolution.GetDocument(changedDocumentId);

                if (oldDocument == null || newDocument == null)
                    continue;
                if (oldDocument.FilePath != null && !seenFiles.Add(oldDocument.FilePath))
                    continue;

                totalFiles++;

                var oldText = await oldDocument.GetTextAsync();
                var newText = await newDocument.GetTextAsync();
                if (oldDocument.FilePath != null)
                    fileWrites.Add(new FileWrite(oldDocument.FilePath, oldText, newText));

                // Diff the documents: the new text is not derived from the old one, so diffing the texts gives one change for the whole file.
                var textChanges = (await newDocument.GetTextChangesAsync(oldDocument)).ToList();
                totalChanges += textChanges.Count();

                // Only include detailed changes for first N files
                if (changes.Count < maxFilesToShow)
                {
                    if (verbosityLevel == "summary")
                    {
                        // Summary: Just file path and count
                        changes.Add(new
                        {
                            filePath = FormatPath(oldDocument.FilePath),
                            changeCount = textChanges.Count()
                        });
                    }
                    else if (verbosityLevel == "compact")
                    {
                        // Compact: Include change locations but no text
                        var documentChanges = new List<object>();
                        foreach (var textChange in textChanges.Take(20))
                        {
                            var lineSpan = oldText.Lines.GetLinePositionSpan(textChange.Span);
                            documentChanges.Add(new
                            {
                                line = lineSpan.Start.Line,
                                column = lineSpan.Start.Character
                            });
                        }

                        changes.Add(new
                        {
                            filePath = FormatPath(oldDocument.FilePath),
                            changeCount = textChanges.Count(),
                            changes = documentChanges,
                            truncated = textChanges.Count() > 20
                        });
                    }
                    else // "full" or any other value
                    {
                        // Full: Include old/new text for each change
                        var documentChanges = new List<object>();
                        foreach (var textChange in textChanges.Take(20))
                        {
                            var lineSpan = oldText.Lines.GetLinePositionSpan(textChange.Span);
                            documentChanges.Add(new
                            {
                                startLine = lineSpan.Start.Line,
                                startColumn = lineSpan.Start.Character,
                                endLine = lineSpan.End.Line,
                                endColumn = lineSpan.End.Character,
                                oldText = textChange.Span.Length > 0 ? oldText.ToString(textChange.Span) : "",
                                newText = textChange.NewText
                            });
                        }

                        changes.Add(new
                        {
                            filePath = FormatPath(oldDocument.FilePath),
                            changeCount = textChanges.Count(),
                            changes = documentChanges,
                            truncated = textChanges.Count() > 20
                        });
                    }
                }
            }
        }

        var filesShown = changes.Count;
        var filesHidden = totalFiles - filesShown;

        // If preview mode, just return the changes
        if (preview)
        {
            var verbosityHint = verbosityLevel == "summary"
                ? "Using verbosity='summary' (file paths + counts only). Use verbosity='compact' for locations or verbosity='full' for detailed text changes."
                : verbosityLevel == "compact"
                    ? "Using verbosity='compact' (locations only). Use verbosity='full' to see old/new text for each change."
                    : null;

            var hints = new List<string>();
            if (filesHidden > 0)
                hints.Add($"Showing first {maxFilesToShow} files. {filesHidden} more files will be changed. Use maxFiles parameter to see more.");
            if (verbosityHint != null)
                hints.Add(verbosityHint);
            if (hints.Count == 0)
                hints.Add("Set preview=false to apply these changes.");

            return CreateSuccessResponse(
                data: new
                {
                    symbolName = symbol.Name,
                    symbolKind = symbol.Kind.ToString(),
                    newName,
                    verbosity = verbosityLevel,
                    changes,
                    preview = true,
                    applied = false
                },
                suggestedNextTools: new[] { "rename_symbol with preview=false to apply changes" },
                totalCount: totalFiles,
                returnedCount: filesShown
            );
        }

        // The rename only edits documents; adding or removing files is not something it can write.
        if (addsOrRemovesDocuments)
        {
            return CreateErrorResponse(
                ErrorCodes.InvalidOperation,
                "The rename would add or remove files, which rename_symbol does not apply",
                hint: "Run it with preview=true to see the edits, and make them with your own edit tools.",
                context: new { symbolName = symbol.Name, newName }
            );
        }

        // The server's text of a file is out of date when the file changed on disk since the
        // server read it, or holds an editor's unsaved buffer. Writing the rename would then
        // overwrite those changes, so nothing is written.
        var staleFiles = new List<string>();
        var diskEncodings = new Dictionary<string, System.Text.Encoding?>();
        foreach (var write in fileWrites)
        {
            var onDisk = File.Exists(write.Path) ? await ReadSourceTextAsync(write.Path, write.OldText.ChecksumAlgorithm) : null;
            if (onDisk == null || !onDisk.ContentEquals(write.OldText))
                staleFiles.Add(write.Path);
            else
                diskEncodings[write.Path] = onDisk.Encoding;
        }

        if (staleFiles.Count > 0)
        {
            return CreateErrorResponse(
                ErrorCodes.InvalidOperation,
                $"{staleFiles.Count} file(s) changed on disk since the server last read them; nothing was written",
                hint: "Call sync_documents with these filePaths, then run rename_symbol again. If a file is open with unsaved changes in an editor, save it first.",
                context: new { symbolName = symbol.Name, newName, staleFiles = staleFiles.Take(50).Select(FormatPath) }
            );
        }

        // Write each changed file once, in the encoding just read from disk: the server's text can be
        // an editor's buffer, whose encoding says nothing about the file. The workspace is not involved:
        // _solution is the server's view of the files, and Workspace.TryApplyChanges would compare
        // against the workspace's older copy and refuse, or write files that only differ there.
        var written = new List<string>();
        var failed = new List<object>();
        _solution = newSolution;
        foreach (var write in fileWrites)
        {
            try
            {
                await WriteSourceTextAsync(write.Path, write.NewText, diskEncodings[write.Path] ?? write.OldText.Encoding);
                written.Add(FormatPath(write.Path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(new { path = FormatPath(write.Path), error = ex.Message });
                foreach (var documentId in _solution.GetDocumentIdsWithFilePath(write.Path))
                    _solution = _solution.WithDocumentText(documentId, write.OldText);
            }
        }

        ClearWorkspaceCaches();

        if (failed.Count > 0)
        {
            return CreateErrorResponse(
                ErrorCodes.AnalysisFailed,
                $"The rename was written to {written.Count} of {fileWrites.Count} files",
                hint: "The files that failed keep the old name, so the code does not compile until they are renamed too. Make the rename in those files with your own edit tools, then call sync_documents with their paths.",
                context: new { symbolName = symbol.Name, newName, failed, written = written.Take(50) }
            );
        }

        return CreateSuccessResponse(
            data: new
            {
                symbolName = symbol.Name,
                symbolKind = symbol.Kind.ToString(),
                newName,
                changes,
                preview = false,
                applied = true
            },
            suggestedNextTools: new[] { "get_diagnostics to verify no issues after rename" },
            totalCount: totalFiles,
            returnedCount: filesShown
        );
    }

    /// <summary>A file that a rename changes: its path, the server's text of it, and the renamed text.</summary>
    private sealed record FileWrite(string Path, Microsoft.CodeAnalysis.Text.SourceText OldText, Microsoft.CodeAnalysis.Text.SourceText NewText);
}
