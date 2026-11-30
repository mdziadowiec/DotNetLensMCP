using Microsoft.CodeAnalysis;

namespace DotNetLensMcp;

public partial class RoslynService
{
    /// <summary>
    /// Get diagnostics (errors, warnings, hints) for a file, project, or the entire solution.
    /// </summary>
    public async Task<object> GetDiagnosticsAsync(string? filePath, string? projectPath, string? severity, bool includeHidden)
    {
        EnsureSolutionLoaded();

        DiagnosticSeverity? severityFilter = null;
        if (!string.IsNullOrEmpty(severity))
        {
            if (!Enum.TryParse<DiagnosticSeverity>(severity, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                return CreateErrorResponse(
                    ErrorCodes.InvalidParameter,
                    $"Unknown severity '{severity}'",
                    hint: "Use Error, Warning, Info or Hidden.",
                    context: new { severity });
            }
            severityFilter = parsed;
        }

        // Each diagnostic with the project it was reported in.
        var found = new List<(Diagnostic Diagnostic, Project Project)>();

        if (!string.IsNullOrEmpty(filePath))
        {
            Document document;
            try
            {
                document = await GetDocumentAsync(filePath);
            }
            catch (FileNotFoundException)
            {
                return CreateErrorResponse(
                    ErrorCodes.FileNotInSolution,
                    $"File not found in solution: {filePath}",
                    hint: "Check the file path or reload the solution",
                    context: new { filePath }
                );
            }

            // A file can belong to several projects, such as each target of a multi-target project,
            // and compile differently in each of them.
            foreach (var documentId in _solution!.GetDocumentIdsWithFilePath(document.FilePath))
            {
                var projectDocument = _solution.GetDocument(documentId);
                var semanticModel = projectDocument == null ? null : await projectDocument.GetSemanticModelAsync();
                if (semanticModel != null)
                    found.AddRange(semanticModel.GetDiagnostics().Select(d => (d, projectDocument!.Project)));
            }
        }
        else
        {
            var (projects, projectError) = ResolveProjects(projectPath);
            if (projects == null)
                return projectError!;

            foreach (var project in projects)
            {
                var compilation = await GetProjectCompilationAsync(project);
                if (compilation != null)
                    found.AddRange(compilation.GetDiagnostics().Select(d => (d, project)));
            }
        }

        // A file compiled for several targets reports the same diagnostic once per target: keep one,
        // and name the targets of a multi-target project it came from.
        var allDiagnostics = found
            .Where(f => severityFilter == null || f.Diagnostic.Severity == severityFilter)
            .Where(f => includeHidden || f.Diagnostic.Severity != DiagnosticSeverity.Hidden)
            .GroupBy(f => (
                f.Diagnostic.Id,
                Path: f.Diagnostic.Location.SourceTree?.FilePath ?? "",
                f.Diagnostic.Location.SourceSpan,
                Message: f.Diagnostic.GetMessage()))
            .Select(group => (
                Diagnostic: group.First().Diagnostic,
                TargetFrameworks: group.Any(f => ProjectBaseName(f.Project.Name) != f.Project.Name)
                    ? group.Select(f => TargetFrameworkOf(f.Project.Name, f.Project.OutputFilePath))
                        .OfType<string>()
                        .Distinct()
                        .Order(StringComparer.Ordinal)
                        .ToList()
                    : null))
            .ToList();

        // Count before the limit, and sort so the limit keeps the most severe diagnostics and the
        // same ones on every call: compilations do not report diagnostics in a fixed order.
        var totalCount = allDiagnostics.Count;
        var errorCount = allDiagnostics.Count(d => d.Diagnostic.Severity == DiagnosticSeverity.Error);
        var warningCount = allDiagnostics.Count(d => d.Diagnostic.Severity == DiagnosticSeverity.Warning);
        var returned = allDiagnostics
            .OrderByDescending(d => d.Diagnostic.Severity)
            .ThenBy(d => d.Diagnostic.Location.SourceTree?.FilePath ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Diagnostic.Location.SourceSpan.Start)
            .ThenBy(d => d.Diagnostic.Id, StringComparer.Ordinal)
            .ThenBy(d => d.Diagnostic.GetMessage(), StringComparer.Ordinal)
            .Take(_maxDiagnostics);

        var diagnosticList = returned.Select(entry =>
        {
            var d = entry.Diagnostic;
            var lineSpan = d.Location.GetLineSpan();
            return new
            {
                id = d.Id,
                severity = d.Severity.ToString(),
                message = d.GetMessage(),
                filePath = FormatPath(lineSpan.Path),
                line = lineSpan.StartLinePosition.Line,
                column = lineSpan.StartLinePosition.Character,
                endLine = lineSpan.EndLinePosition.Line,
                endColumn = lineSpan.EndLinePosition.Character,
                targetFrameworks = entry.TargetFrameworks
            };
        }).ToList();

        return CreateSuccessResponse(
            data: new
            {
                errorCount,
                warningCount,
                diagnostics = diagnosticList
            },
            suggestedNextTools: errorCount > 0 || warningCount > 0
                ? new[]
                {
                    "get_code_fixes for a diagnostic to see available fixes",
                    "apply_code_fix to apply a fix automatically"
                }
                : new[]
                {
                    "No diagnostics found - solution is healthy"
                },
            totalCount: totalCount,
            returnedCount: diagnosticList.Count
        );
    }
}
