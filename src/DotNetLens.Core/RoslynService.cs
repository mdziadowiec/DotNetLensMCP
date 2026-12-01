using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;

namespace DotNetLensMcp;

public partial class RoslynService : IDisposable
{
    private MSBuildWorkspace? _workspace;
    private Solution? _solution;
    private readonly Dictionary<string, Document> _documentCache = new();
    internal readonly ConcurrentDictionary<ProjectId, Compilation> _compilationCache = new();
    private readonly int _maxDiagnostics;
    private readonly int _timeoutSeconds;
    private readonly bool _useAbsolutePaths;

    private DateTime? _solutionLoadedAt;
    private IReadOnlyList<AnalyzerNeedingNewerCompiler> _analyzersNeedingNewerCompiler = [];
    private int _projectsWithoutBuildOutput;

    private static readonly CSharpSyntaxStrategy _csSyntax = new();
    private static readonly VbNetSyntaxStrategy  _vbSyntax = new();

    private PEFileCache? _peFileCache;
    private IlDisassemblerAdapter? _ilDisassembler;

    private IlDisassemblerAdapter GetDisassembler()
    {
        _peFileCache ??= new PEFileCache();
        _ilDisassembler ??= new IlDisassemblerAdapter(_peFileCache);
        return _ilDisassembler;
    }

    private async Task<IAssemblySymbol?> FindAssemblySymbolAsync(string assemblyName)
    {
        foreach (var project in _solution!.Projects)
        {
            var compilation = await GetProjectCompilationAsync(project);
            if (compilation == null) continue;
            foreach (var asm in compilation.SourceModule.ReferencedAssemblySymbols)
            {
                if (string.Equals(asm.Identity.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    return asm;
            }
        }
        return null;
    }

    private string? FindAssemblyPath(IAssemblySymbol assembly)
    {
        foreach (var compilation in _compilationCache.Values)
        {
            foreach (var reference in compilation.References.OfType<PortableExecutableReference>())
            {
                var refAsm = compilation.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol;
                if (refAsm != null && SymbolEqualityComparer.Default.Equals(refAsm, assembly))
                    return reference.FilePath;
            }
        }
        return null;
    }

    private static IEnumerable<INamedTypeSymbol> GetAllNamedTypesInNamespace(INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers()) yield return type;
        foreach (var child in ns.GetNamespaceMembers())
            foreach (var type in GetAllNamedTypesInNamespace(child)) yield return type;
    }

    private ILanguageSyntaxStrategy SyntaxStrategy(Document doc)  => IsVisualBasicDocument(doc) ? _vbSyntax : _csSyntax;
    private ILanguageSyntaxStrategy SyntaxStrategy(bool isVb)     => isVb ? _vbSyntax : _csSyntax;
    private ICodeValidationStrategy ValidationStrategy(bool isVb) => isVb ? _vbSyntax : _csSyntax;

    public RoslynService()
    {
        _maxDiagnostics = int.TryParse(Environment.GetEnvironmentVariable("ROSLYN_MAX_DIAGNOSTICS"), out var maxDiag)
            ? maxDiag : 100;
        _timeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable("ROSLYN_TIMEOUT_SECONDS"), out var timeout)
            ? timeout : 30;
        _useAbsolutePaths = Environment.GetEnvironmentVariable("DOTNETLENS_ABSOLUTE_PATHS")?.ToLower() == "true";
    }

    /// <summary>
    /// Gets the most diagnostics that get_diagnostics returns; <c>ROSLYN_MAX_DIAGNOSTICS</c>, 100 by default.
    /// </summary>
    internal int MaxDiagnostics
    {
        get => _maxDiagnostics;
        init => _maxDiagnostics = value;
    }

    /// <summary>
    /// Gets or sets the token that cancels the tool call running in the current async flow.
    /// </summary>
    /// <remarks>
    /// The host sets it before it runs a tool, so a client that gives up stops the call's timed
    /// operations (reference searches and the like) without every tool taking a token. Set it inside
    /// the async method that runs the tool: the value then reverts when that method returns.
    /// </remarks>
    public CancellationToken CallCancellation
    {
        get => _callCancellation.Value;
        set => _callCancellation.Value = value;
    }

    private readonly AsyncLocal<CancellationToken> _callCancellation = new();

    /// <summary>
    /// Creates a <see cref="CancellationTokenSource"/> that cancels after <see cref="_timeoutSeconds"/>,
    /// or earlier when <see cref="CallCancellation"/> is canceled.
    /// Use one per top-level tool invocation to bound the whole operation.
    /// </summary>
    private CancellationTokenSource CreateTimeoutCts()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_callCancellation.Value);
        cts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        return cts;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _workspace?.Dispose();
        _peFileCache?.Dispose();
    }

    // Helper method for glob pattern matching (supports * and ? wildcards)
    private static bool MatchesGlobPattern(string input, string pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return true;

        // Convert glob pattern to regex
        // Escape regex special chars except * and ?
        var regexPattern = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace("\\*", ".*")  // * matches any characters
            .Replace("\\?", ".")   // ? matches single character
            + "$";

        return System.Text.RegularExpressions.Regex.IsMatch(input, regexPattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }


    /// <summary>
    /// Creates a standardized success response with metadata.
    /// </summary>
    private object CreateSuccessResponse(object data, string[]? suggestedNextTools = null,
        int? totalCount = null, int? returnedCount = null, string? verbosity = null)
    {
        return new
        {
            success = true,
            data,
            meta = new ResponseMetadata
            {
                TotalCount = totalCount,
                ReturnedCount = returnedCount,
                Truncated = totalCount.HasValue && returnedCount.HasValue && returnedCount < totalCount,
                SuggestedNextTools = suggestedNextTools,
                Verbosity = verbosity
            }
        };
    }

    /// <summary>
    /// Creates a standardized error response with recovery hints.
    /// </summary>
    private object CreateErrorResponse(string code, string message, string? hint = null, object? context = null)
    {
        return new
        {
            success = false,
            error = new RoslynError
            {
                Code = code,
                Message = message,
                Hint = hint,
                Context = context
            }
        };
    }

    /// <summary>
    /// Formats a file path as relative or absolute based on configuration.
    /// Default is relative paths to save tokens. Set DOTNETLENS_ABSOLUTE_PATHS=true for absolute.
    /// Normalizes path separators to forward slashes for cross-platform consistency.
    /// </summary>
    private string FormatPath(string? absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath))
            return absolutePath ?? "";

        if (_useAbsolutePaths || _solution?.FilePath == null)
            return NormalizePath(absolutePath);

        var solutionDir = Path.GetDirectoryName(_solution.FilePath);
        if (string.IsNullOrEmpty(solutionDir))
            return NormalizePath(absolutePath);

        try
        {
            var relativePath = Path.GetRelativePath(solutionDir, absolutePath);
            return NormalizePath(relativePath);
        }
        catch
        {
            return NormalizePath(absolutePath); // Fallback to absolute on any error
        }
    }

    /// <summary>
    /// Normalizes path separators to forward slashes for cross-platform consistency.
    /// </summary>
    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/');
    }

    /// <summary>
    /// Platform-aware path comparison: case-insensitive on Windows, case-sensitive on Linux/macOS.
    /// Matches file system behavior on each platform.
    /// </summary>
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;



    /// <summary>
    /// Finds the one type that a name given to a tool refers to.
    /// </summary>
    /// <remarks>
    /// The stages run in order across the whole solution, and a later stage runs only when an
    /// earlier one found nothing, so an exact name in any project beats a partial one in another:
    /// <list type="number">
    /// <item>The full metadata name, such as <c>Ns.Outer+Inner</c>, in source or in a referenced assembly.</item>
    /// <item>A source type whose name equals the name given, or whose qualified name ends with it (<c>Daemon.RequestQueue</c>).</item>
    /// <item>A source type whose name contains the name given.</item>
    /// </list>
    /// A stage that finds several different types reports them, rather than picking one.
    /// </remarks>
    /// <param name="typeName">The name the tool was given.</param>
    /// <param name="role">How the error message names the type, such as <c>Base type</c>.</param>
    /// <returns>The type, or an error response: <c>TYPE_NOT_FOUND</c> or <c>AMBIGUOUS_TYPE</c>.</returns>
    private async Task<(INamedTypeSymbol? Type, object? Error)> ResolveTypeAsync(string typeName, string role = "Type")
    {
        EnsureSolutionLoaded();
        using var cts = CreateTimeoutCts();

        INamedTypeSymbol? metadataMatch = null;
        foreach (var project in _solution!.Projects)
        {
            var compilation = await GetProjectCompilationAsync(project);
            if (compilation == null) continue;

            // "Godot." is kept from the upstream project, which targeted Godot game code.
            var type = compilation.GetTypeByMetadataName(typeName)
                ?? compilation.GetTypeByMetadataName($"Godot.{typeName}");
            if (type == null) continue;
            if (type.Locations.Any(loc => loc.IsInSource)) return (type, null);
            metadataMatch ??= type;
        }
        if (metadataMatch != null) return (metadataMatch, null);

        var simpleName = typeName[(typeName.LastIndexOf('.') + 1)..];
        var qualifiedSuffix = "." + typeName;

        var exact = await FindSourceTypesAsync(
            name => name.Equals(simpleName, StringComparison.OrdinalIgnoreCase),
            type =>
            {
                var qualified = QualifiedName(type);
                return qualified.Equals(typeName, StringComparison.OrdinalIgnoreCase)
                    || qualified.EndsWith(qualifiedSuffix, StringComparison.OrdinalIgnoreCase)
                    || typeName == simpleName;
            },
            cts.Token);

        var candidates = exact.Count > 0
            ? exact
            : await FindSourceTypesAsync(
                name => name.Contains(simpleName, StringComparison.OrdinalIgnoreCase),
                _ => true,
                cts.Token);

        if (candidates.Count == 1)
            return (candidates[0], null);

        if (candidates.Count == 0)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.TypeNotFound,
                $"{role} '{typeName}' not found",
                hint: "Pass the fully qualified name (Namespace.Type), or find the type with search_symbols.",
                context: new { typeName }));
        }

        const int maxCandidates = 20;
        return (null, CreateErrorResponse(
            ErrorCodes.AmbiguousType,
            $"{role} name '{typeName}' matches {candidates.Count} types",
            hint: "Pass one of the fully qualified names listed in candidates.",
            context: new
            {
                typeName,
                partialMatch = exact.Count == 0,
                totalCandidates = candidates.Count,
                candidates = candidates
                    .Take(maxCandidates)
                    .Select(type => new
                    {
                        fullyQualifiedName = QualifiedName(type),
                        assembly = type.ContainingAssembly?.Name,
                        location = GetSymbolLocation(type)
                    })
            }));
    }

    /// <summary>
    /// Finds the source types whose name passes <paramref name="namePredicate"/> and that pass
    /// <paramref name="filter"/>, one per qualified name and assembly, sorted by qualified name.
    /// </summary>
    /// <remarks>
    /// A project that targets several frameworks declares each of its types once per target; the
    /// assembly name is the same for each, so they count as one type.
    /// </remarks>
    private async Task<List<INamedTypeSymbol>> FindSourceTypesAsync(
        Func<string, bool> namePredicate,
        Func<INamedTypeSymbol, bool> filter,
        CancellationToken cancellationToken)
    {
        var symbols = await SymbolFinder.FindSourceDeclarationsAsync(
            _solution!, namePredicate, SymbolFilter.Type, cancellationToken);

        return symbols
            .OfType<INamedTypeSymbol>()
            .Where(filter)
            .GroupBy(type => (QualifiedName(type), type.ContainingAssembly?.Name))
            .Select(group => group.First())
            .OrderBy(type => QualifiedName(type), StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Picks the method a tool works on from the overloads with the name it was given.
    /// </summary>
    /// <param name="overloads">The methods with that name, in the order <c>overloadIndex</c> counts them.</param>
    /// <param name="type">The type the methods were looked up on, for error messages.</param>
    /// <param name="methodName">The method name the tool was given.</param>
    /// <param name="overloadIndex">The zero-based overload the caller asked for, or <see langword="null"/>.</param>
    /// <returns>
    /// The method, or an error response: <c>SYMBOL_NOT_FOUND</c> when there is no such method,
    /// <c>INVALID_PARAMETER</c> when <paramref name="overloadIndex"/> is out of range, and
    /// <c>AMBIGUOUS_METHOD</c> when there are several overloads and no index. The last two list the overloads.
    /// </returns>
    private (IMethodSymbol? Method, object? Error) SelectOverload(
        IReadOnlyList<IMethodSymbol> overloads,
        INamedTypeSymbol type,
        string methodName,
        int? overloadIndex)
    {
        var typeName = QualifiedName(type);

        if (overloads.Count == 0)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.SymbolNotFound,
                $"Method '{methodName}' not found on type '{typeName}'",
                hint: $"Use get_type_members for {typeName} with memberKind='Method' to see its methods.",
                context: new { typeName, methodName }));
        }

        if (overloadIndex is int index)
        {
            if (index >= 0 && index < overloads.Count)
                return (overloads[index], null);

            return (null, CreateErrorResponse(
                ErrorCodes.InvalidParameter,
                $"overloadIndex {index} is out of range: '{methodName}' has {overloads.Count} overload(s), numbered from 0",
                context: new { typeName, methodName, overloadIndex, overloads = DescribeOverloads(overloads) }));
        }

        if (overloads.Count == 1)
            return (overloads[0], null);

        return (null, CreateErrorResponse(
            ErrorCodes.AmbiguousMethod,
            $"Method '{methodName}' on type '{typeName}' has {overloads.Count} overloads",
            hint: "Pass overloadIndex to pick one of the overloads listed.",
            context: new { typeName, methodName, overloads = DescribeOverloads(overloads) }));
    }

    /// <summary>
    /// Finds the projects that a tool's project argument refers to.
    /// </summary>
    /// <remarks>
    /// A project that targets several frameworks is loaded once per target, named <c>Name(net8.0)</c>
    /// and so on. Its plain name matches every target; the name with a framework matches that one.
    /// The argument can also be the path of the project file, absolute or relative to the solution.
    /// </remarks>
    /// <param name="nameOrPath">The tool's argument; <see langword="null"/> or empty means every project.</param>
    /// <returns>The projects, or a <c>PROJECT_NOT_FOUND</c> error that lists the project names.</returns>
    private (IReadOnlyList<Project>? Projects, object? Error) ResolveProjects(string? nameOrPath)
    {
        EnsureSolutionLoaded();
        var all = _solution!.Projects.ToList();
        if (string.IsNullOrWhiteSpace(nameOrPath))
            return (all, null);

        var value = nameOrPath.Trim();
        var matches = all.Where(p => p.Name.Equals(value, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = all.Where(p => ProjectBaseName(p.Name).Equals(value, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            var fullPath = Path.GetFullPath(value, Path.GetDirectoryName(_solution.FilePath) ?? Directory.GetCurrentDirectory());
            matches = all.Where(p => p.FilePath != null
                && string.Equals(Path.GetFullPath(p.FilePath), fullPath, PathComparison)).ToList();
        }

        if (matches.Count > 0)
            return (matches, null);

        return (null, CreateErrorResponse(
            ErrorCodes.ProjectNotFound,
            $"Project '{value}' not found in the solution",
            hint: "Pass a project name from availableProjects, or the path of the project file.",
            context: new
            {
                project = value,
                availableProjects = all.Select(p => ProjectBaseName(p.Name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .Take(100)
            }));
    }

    // A source file that is compiled in several projects, such as each target of a multi-target
    // project or a linked file, is analyzed once per project. The helpers below report what such
    // a file contains once.

    /// <summary>
    /// The source locations of <paramref name="references"/>, each once.
    /// </summary>
    private static List<ReferenceLocation> DistinctSourceReferences(IEnumerable<ReferencedSymbol> references) =>
        references
            .SelectMany(r => r.Locations)
            .Where(l => l.Location.IsInSource)
            .DistinctBy(l => (l.Location.SourceTree!.FilePath, l.Location.SourceSpan))
            .ToList();

    /// <summary>
    /// The source call sites of <paramref name="callers"/>, each once, with the method that calls from it.
    /// </summary>
    private static List<(ISymbol CallingSymbol, Location Location)> DistinctCallSites(IEnumerable<SymbolCallerInfo> callers) =>
        callers
            .SelectMany(c => c.Locations.Where(l => l.IsInSource).Select(l => (c.CallingSymbol, Location: l)))
            .DistinctBy(site => (site.Location.SourceTree!.FilePath, site.Location.SourceSpan))
            .ToList();

    /// <summary>
    /// The declarations a tool has reported, to report each once.
    /// </summary>
    private sealed class SeenDeclarations
    {
        private readonly HashSet<(string FilePath, int Start, SymbolKind Kind, string Name)> _seen = new();

        /// <summary>
        /// Records <paramref name="symbol"/>.
        /// </summary>
        /// <returns>
        /// <see langword="false"/> when the same declaration was recorded from another project;
        /// otherwise <see langword="true"/>, also for a symbol that is not declared in source.
        /// </returns>
        public bool Add(ISymbol symbol)
        {
            var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
            return location == null
                || _seen.Add((location.SourceTree!.FilePath, location.SourceSpan.Start, symbol.Kind, symbol.MetadataName));
        }
    }

    /// <summary>
    /// A result list that keeps one copy of results that serialize to the same JSON.
    /// </summary>
    /// <remarks>
    /// For tools that scan the documents of each project: the same finding in the same file has
    /// the same location and text in every project, so its copies serialize alike. Because a
    /// copy is never added, <see cref="List{T}.Count"/> counts distinct results, and a tool's
    /// result limit stays exact.
    /// </remarks>
    private sealed class UniqueResultList : List<object>
    {
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        public new void Add(object item)
        {
            if (_seen.Add(System.Text.Json.JsonSerializer.Serialize(item)))
                base.Add(item);
        }
    }

    /// <summary>
    /// The number of source lines a type's declarations span, summed over the parts of a partial type.
    /// </summary>
    private static int DeclarationLineCount(INamedTypeSymbol type) =>
        type.DeclaringSyntaxReferences.Sum(reference =>
        {
            var node = WholeDeclaration(reference.GetSyntax());
            var span = node.SyntaxTree.GetLineSpan(node.Span);
            return span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
        });

    /// <summary>
    /// Keeps one entry per type declaration: the one with the most members, since a file compiled
    /// for several targets can declare different members in each.
    /// </summary>
    private static List<(INamedTypeSymbol type, int memberCount, int lineCount)> OnePerDeclaration(
        IEnumerable<(INamedTypeSymbol type, int memberCount, int lineCount)> types) =>
        types
            .GroupBy(t => t.type.Locations.FirstOrDefault(l => l.IsInSource) is { } location
                ? $"{location.SourceTree!.FilePath}|{location.SourceSpan.Start}"
                : QualifiedName(t.type))
            .Select(group => group.MaxBy(t => t.memberCount))
            .ToList();

    /// <summary>The project name without the <c>(net8.0)</c> suffix of a multi-target project.</summary>
    private static string ProjectBaseName(string projectName)
    {
        var open = projectName.LastIndexOf('(');
        return open > 0 && projectName.EndsWith(')') ? projectName[..open] : projectName;
    }

    private IEnumerable<object> DescribeOverloads(IReadOnlyList<IMethodSymbol> overloads) =>
        overloads.Select((method, index) => new
        {
            overloadIndex = index,
            signature = QualifiedName(method),
            location = GetSymbolLocation(method)
        });

    /// <summary>
    /// Checks if a type has a specific attribute (by simple name).
    /// </summary>
    private static bool HasAttribute(ISymbol symbol, string attributeName)
    {
        return symbol.GetAttributes().Any(attr =>
            attr.AttributeClass?.Name.Equals(attributeName, StringComparison.OrdinalIgnoreCase) == true ||
            attr.AttributeClass?.Name.Equals($"{attributeName}Attribute", StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>
    /// Gets the source location of a symbol, if available.
    /// </summary>
    private object? GetSymbolLocation(ISymbol symbol)
    {
        var location = symbol.Locations.FirstOrDefault(loc => loc.IsInSource);
        if (location == null) return null;

        var lineSpan = location.GetLineSpan();
        return new
        {
            filePath = FormatPath(lineSpan.Path),
            line = lineSpan.StartLinePosition.Line,
            column = lineSpan.StartLinePosition.Character
        };
    }

    /// <summary>
    /// Returns the declaration of a symbol in the loaded solution when the compiler sees the symbol only as metadata.
    /// </summary>
    /// <remarks>
    /// Roslyn compiles a project in another language (a VB.NET project referenced from C#, or the reverse)
    /// as a metadata reference, so the symbols that the referencing code resolves have no source location.
    /// Use the result for locations and for walking into the declaration. Keep names from the original
    /// symbol: the declaration renders in its own language's syntax.
    /// </remarks>
    /// <returns>
    /// The source declaration; or <paramref name="symbol"/> itself when it already has a source location
    /// or is not declared in the solution.
    /// </returns>
    private async Task<ISymbol> ToSourceDefinitionAsync(ISymbol symbol, CancellationToken ct = default)
    {
        if (_solution == null || symbol.Locations.Any(l => l.IsInSource))
            return symbol;

        return await SymbolFinder.FindSourceDefinitionAsync(symbol, _solution, ct) ?? symbol;
    }

    /// <summary>
    /// Formats a symbol as a qualified name, such as <c>Ns.Type.Method(int)</c>, in either language.
    /// </summary>
    /// <remarks>
    /// <see cref="ISymbol.ToDisplayString(SymbolDisplayFormat?)"/> without a format uses each
    /// language's error-message format, and the Visual Basic one renders a member as its declaration
    /// (<c>Public Function GetValue() As Integer</c>) with no containing type. The C# format names
    /// members of both languages the same way, with parameter types in the symbol's own language.
    /// </remarks>
    private static string QualifiedName(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    /// <summary>
    /// Gets the in-source locations of a symbol, also when it is declared in a project of another language.
    /// </summary>
    /// <returns>The in-source locations; empty when the symbol is declared outside the solution.</returns>
    private async Task<IReadOnlyList<Location>> GetSourceLocationsAsync(ISymbol symbol, CancellationToken ct = default)
    {
        var declaration = await ToSourceDefinitionAsync(symbol, ct);
        return declaration.Locations.Where(l => l.IsInSource).ToList();
    }


    public async Task<object> LoadSolutionAsync(string solutionPath)
    {
        if (!File.Exists(solutionPath))
        {
            return CreateErrorResponse(
                ErrorCodes.FileNotFound,
                $"Solution file not found: {solutionPath}",
                hint: "Verify the path is correct and the file exists",
                context: new { solutionPath }
            );
        }

        // Dispose existing workspace
        _workspace?.Dispose();
        _documentCache.Clear();
        _compilationCache.Clear();

        _workspace = MSBuildWorkspace.Create();
        _workspace.RegisterWorkspaceFailedHandler(args =>
        {
            Console.Error.WriteLine($"[Warning] Workspace: {args.Diagnostic.Message}");
        });

        _solution = await _workspace.OpenSolutionAsync(solutionPath);
        _solutionLoadedAt = DateTime.UtcNow;

        var projectCount = _solution.ProjectIds.Count;
        var documentCount = _solution.Projects.Sum(p => p.DocumentIds.Count);

        (_solution, var strippedCount) = StripUnresolvedAnalyzerReferences(_solution);
        if (strippedCount > 0)
            Console.Error.WriteLine($"[Warning] Stripped {strippedCount} UnresolvedAnalyzerReference(s) — analyzer NuGet packages not restored. Run 'dotnet restore' if analyzer diagnostics are needed.");

        _analyzersNeedingNewerCompiler = FindAnalyzersNeedingNewerCompiler(_solution);
        foreach (var analyzer in _analyzersNeedingNewerCompiler)
            Console.Error.WriteLine($"[Warning] {analyzer.Assembly} needs Roslyn {analyzer.RequiredCompilerVersion}; this server runs {ServerCompilerVersion}. Its source generators do not run.");

        _projectsWithoutBuildOutput = _solution.Projects.Count(p => p.OutputFilePath != null && !File.Exists(p.OutputFilePath));
        if (_projectsWithoutBuildOutput > 0)
            Console.Error.WriteLine($"[Warning] {_projectsWithoutBuildOutput} of {projectCount} projects have no build output; searches that find nothing may be incomplete.");

        return CreateSuccessResponse(
            data: new
            {
                solutionPath,
                projectCount,
                documentCount,
                unresolvedAnalyzerReferencesStripped = strippedCount,
                analyzersNeedingNewerCompiler = DescribeAnalyzersNeedingNewerCompiler(),
                projectsWithoutBuildOutput = _projectsWithoutBuildOutput
            },
            suggestedNextTools: new[]
            {
                "get_project_structure to see solution structure",
                "search_symbols to find code",
                "get_diagnostics to check for issues"
            }
        );
    }

    /// <summary>
    /// An analyzer assembly built against a newer Roslyn than the one this server runs. Roslyn does
    /// not load such an assembly, so its source generators do not run and the code they would
    /// generate is missing from the workspace: Razor components, for example.
    /// </summary>
    internal sealed record AnalyzerNeedingNewerCompiler(
        string Assembly, string Path, Version RequiredCompilerVersion, IReadOnlyList<string> Projects);

    internal static Version ServerCompilerVersion { get; } = typeof(Compilation).Assembly.GetName().Version!;

    /// <summary>
    /// Finds the analyzer assemblies of <paramref name="solution"/> that reference a newer
    /// <c>Microsoft.CodeAnalysis</c> than this server runs, by reading their metadata.
    /// </summary>
    /// <remarks>
    /// The SDK ships its source generators, such as Razor's, built against its own compiler. A
    /// newer SDK than this server's Roslyn makes them fail to load, which Roslyn reports only as
    /// a warning that the workspace never shows.
    /// </remarks>
    internal static List<AnalyzerNeedingNewerCompiler> FindAnalyzersNeedingNewerCompiler(Solution solution)
    {
        var result = new List<AnalyzerNeedingNewerCompiler>();
        var byPath = solution.Projects
            .SelectMany(project => project.AnalyzerReferences
                .Where(reference => !string.IsNullOrEmpty(reference.FullPath))
                .Select(reference => (Path: reference.FullPath!, Project: ProjectBaseName(project.Name))))
            .GroupBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase);

        foreach (var group in byPath)
        {
            var required = ReferencedCompilerVersion(group.Key);
            if (required == null || required <= ServerCompilerVersion)
                continue;

            result.Add(new AnalyzerNeedingNewerCompiler(
                System.IO.Path.GetFileName(group.Key),
                group.Key,
                required,
                group.Select(entry => entry.Project).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList()));
        }

        return result;
    }

    /// <summary>
    /// The version of <c>Microsoft.CodeAnalysis</c> that the assembly at <paramref name="path"/> references.
    /// </summary>
    /// <returns><see langword="null"/> when it references none, or the file cannot be read as an assembly.</returns>
    internal static Version? ReferencedCompilerVersion(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var peReader = new System.Reflection.PortableExecutable.PEReader(stream);
            if (!peReader.HasMetadata)
                return null;

            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(peReader);
            foreach (var handle in metadata.AssemblyReferences)
            {
                var reference = metadata.GetAssemblyReference(handle);
                if (metadata.StringComparer.Equals(reference.Name, "Microsoft.CodeAnalysis"))
                    return reference.Version;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
        }

        return null;
    }

    /// <summary>
    /// A warning for a search across projects that found nothing, when some projects have no build
    /// output; <see langword="null"/> otherwise.
    /// </summary>
    /// <remarks>
    /// In a solution that has not been built, code that the build generates, such as the classes
    /// of XAML files, is missing, and code that uses it does not resolve. On a large unbuilt
    /// solution, find_implementations reported no implementations of an interface that has seven.
    /// </remarks>
    private string? EmptyResultWarning(int resultCount) =>
        resultCount == 0 && _projectsWithoutBuildOutput > 0
            ? $"{_projectsWithoutBuildOutput} of {_solution?.ProjectIds.Count} projects have no build output, so code generated during the build is missing and this result may be incomplete. Confirm it with a text search."
            : null;

    /// <summary>
    /// The analyzers found by <see cref="FindAnalyzersNeedingNewerCompiler"/>, for a tool response;
    /// <see langword="null"/> when there are none.
    /// </summary>
    private object? DescribeAnalyzersNeedingNewerCompiler()
    {
        if (_analyzersNeedingNewerCompiler.Count == 0)
            return null;

        const int maxProjects = 10;
        return new
        {
            serverCompilerVersion = ServerCompilerVersion.ToString(),
            impact = "Roslyn does not load these assemblies, so their source generators do not run and the code they generate (Razor components, for example) is missing. Update DotNetLens to a build with a newer Roslyn.",
            assemblies = _analyzersNeedingNewerCompiler.Select(analyzer => new
            {
                assembly = analyzer.Assembly,
                path = analyzer.Path,
                requiredCompilerVersion = analyzer.RequiredCompilerVersion.ToString(),
                projectCount = analyzer.Projects.Count,
                projects = analyzer.Projects.Take(maxProjects)
            })
        };
    }

    /// MSBuildWorkspace creates UnresolvedAnalyzerReference objects for analyzer packages whose DLLs
    /// cannot be found. SymbolFinder.FindReferencesAsync/FindCallersAsync traverse all projects and
    /// hit an internal Roslyn switch that has no case for this type, throwing an exception.
    /// Stripping them is safe: unresolved references can never contribute analyzers anyway.
    private static (Solution solution, int strippedCount) StripUnresolvedAnalyzerReferences(Solution solution)
    {
        const string unresolvedTypeName = "Microsoft.CodeAnalysis.Diagnostics.UnresolvedAnalyzerReference";
        var strippedCount = 0;

        foreach (var project in solution.Projects)
        {
            var resolved = project.AnalyzerReferences
                .Where(r => r.GetType().FullName != unresolvedTypeName)
                .ToImmutableArray();

            var removedFromProject = project.AnalyzerReferences.Count - resolved.Length;
            if (removedFromProject > 0)
            {
                solution = solution.WithProjectAnalyzerReferences(project.Id, resolved);
                strippedCount += removedFromProject;
            }
        }

        return (solution, strippedCount);
    }

    /// <summary>
    /// Synchronize document changes from disk into the loaded solution.
    /// Agent is responsible for calling this after using Edit/Write tools.
    /// </summary>
    public async Task<object> SyncDocumentsAsync(List<string>? filePaths)
    {
        if (_solution == null || _workspace == null)
        {
            return CreateErrorResponse(
                ErrorCodes.SolutionNotLoaded,
                "No solution loaded. Call load_solution first.",
                hint: "Use load_solution before syncing documents"
            );
        }

        var solutionDir = Path.GetDirectoryName(_solution.FilePath);
        var updated = new List<string>();
        var added = new List<string>();
        var removed = new List<string>();
        var errors = new List<object>();

        // Get all documents in solution for lookup. A single file path can map to
        // multiple documents when it is linked/shared across projects (e.g. the same
        // <Compile Include/Link> appears in two projects), so group by path instead of
        // using ToDictionary, which would throw a duplicate-key ArgumentException.
        var pathComparer = PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var documentsByPath = _solution.Projects
            .SelectMany(p => p.Documents)
            .Where(d => d.FilePath != null)
            .GroupBy(d => Path.GetFullPath(d.FilePath!), pathComparer)
            .ToDictionary(g => g.Key, g => g.ToList(), pathComparer);

        // Determine which files to sync
        IEnumerable<string> pathsToSync;
        if (filePaths != null && filePaths.Count > 0)
        {
            // Sync specific files
            pathsToSync = filePaths.Select(p =>
            {
                if (Path.IsPathRooted(p))
                    return Path.GetFullPath(p);
                return Path.GetFullPath(Path.Combine(solutionDir ?? "", p));
            });
        }
        else
        {
            // Sync all documents - check each for changes
            pathsToSync = documentsByPath.Keys.ToList();
        }

        foreach (var fullPath in pathsToSync)
        {
            try
            {
                var fileExists = File.Exists(fullPath);
                var docExists = documentsByPath.TryGetValue(fullPath, out var existingDocs);

                if (fileExists && docExists)
                {
                    // Update existing document(s) whose text or encoding differs from the file.
                    // The same file may back several documents when linked across projects —
                    // update the text in all of them so every compilation reflects the change on disk.
                    var oldText = await existingDocs![0].GetTextAsync();
                    var sourceText = await ReadSourceTextAsync(fullPath, oldText.ChecksumAlgorithm);
                    if (sourceText.ContentEquals(oldText) && SameEncoding(sourceText, oldText))
                        continue;

                    foreach (var existingDoc in existingDocs)
                    {
                        _solution = _solution.WithDocumentText(existingDoc.Id, sourceText);
                    }
                    updated.Add(FormatPath(fullPath));
                }
                else if (fileExists && !docExists)
                {
                    // Add new document - need to find the right project
                    var project = FindProjectForFile(fullPath);
                    if (project != null)
                    {
                        var sourceText = await ReadSourceTextAsync(fullPath, SourceHashAlgorithm.Sha256);
                        var docId = DocumentId.CreateNewId(project.Id);
                        var fileName = Path.GetFileName(fullPath);

                        // Determine folders from path relative to project
                        var projectDir = Path.GetDirectoryName(project.FilePath);
                        var folders = new List<string>();
                        if (projectDir != null && fullPath.StartsWith(projectDir, PathComparison))
                        {
                            var relativePath = Path.GetRelativePath(projectDir, fullPath);
                            var relativeDir = Path.GetDirectoryName(relativePath);
                            if (!string.IsNullOrEmpty(relativeDir))
                            {
                                folders = relativeDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToList();
                            }
                        }

                        _solution = _solution.AddDocument(docId, fileName, sourceText, folders, fullPath);
                        added.Add(FormatPath(fullPath));
                    }
                    else
                    {
                        errors.Add(new { path = FormatPath(fullPath), error = "Could not determine project for file" });
                    }
                }
                else if (!fileExists && docExists)
                {
                    // Remove deleted document(s) across all projects that referenced it.
                    foreach (var existingDoc in existingDocs!)
                    {
                        _solution = _solution.RemoveDocument(existingDoc.Id);
                    }
                    removed.Add(FormatPath(fullPath));
                }
                // else: file doesn't exist and not in solution - nothing to do
            }
            catch (Exception ex)
            {
                errors.Add(new { path = FormatPath(fullPath), error = ex.Message });
            }
        }

        if (updated.Count > 0 || added.Count > 0 || removed.Count > 0)
        {
            _documentCache.Clear();
            _compilationCache.Clear();
        }

        // A sync of every document of a large solution can change thousands of files, which would
        // be a reply too large for the client to accept. The counts stay exact.
        const int maxListedFiles = 50;
        return CreateSuccessResponse(
            data: new
            {
                updated = updated.Count,
                added = added.Count,
                removed = removed.Count,
                totalSynced = updated.Count + added.Count + removed.Count,
                updatedFiles = updated.Take(maxListedFiles),
                addedFiles = added.Take(maxListedFiles),
                removedFiles = removed.Take(maxListedFiles),
                filesListTruncated = updated.Count > maxListedFiles || added.Count > maxListedFiles || removed.Count > maxListedFiles ? true : (bool?)null,
                errors = errors.Count > 0 ? errors.Take(maxListedFiles) : null
            },
            suggestedNextTools: new[]
            {
                "get_diagnostics to check for errors after sync",
                "search_symbols to find updated code"
            }
        );
    }

    /// <summary>
    /// Find the best project for a file based on its path.
    /// </summary>
    private Project? FindProjectForFile(string filePath)
    {
        if (_solution == null) return null;

        var fileDir = Path.GetDirectoryName(filePath);
        if (fileDir == null) return null;

        // Find project whose directory is an ancestor of the file
        Project? bestMatch = null;
        int bestMatchLength = 0;

        foreach (var project in _solution.Projects)
        {
            var projectDir = Path.GetDirectoryName(project.FilePath);
            if (projectDir != null && fileDir.StartsWith(projectDir, PathComparison))
            {
                if (projectDir.Length > bestMatchLength)
                {
                    bestMatch = project;
                    bestMatchLength = projectDir.Length;
                }
            }
        }

        return bestMatch;
    }

    public Task<object> GetHealthCheckAsync()
    {
        var serverVersion = typeof(RoslynService).Assembly
            .GetName().Version is { } ver ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "unknown";

        if (_solution == null || _workspace == null)
        {
            return Task.FromResult<object>(new
            {
                status = "Not Ready",
                serverVersion,
                message = "No solution loaded. Call roslyn:load_solution first or set DOTNET_SOLUTION_PATH environment variable.",
                solution = (object?)null,
                workspace = (object?)null
            });
        }

        // No diagnostic counts: they need compilations, which take seconds to minutes on a large
        // solution, and the health check must answer at once. get_diagnostics reports errors.
        var projectCount = _solution.ProjectIds.Count;
        var documentCount = _solution.Projects.Sum(p => p.DocumentIds.Count);

        return Task.FromResult<object>(new
        {
            status = "Ready",
            serverVersion,
            message = "Roslyn MCP Server is operational",
            solution = new
            {
                loaded = true,
                path = _solution.FilePath,
                projects = projectCount,
                documents = documentCount,
                projectsWithoutBuildOutput = _projectsWithoutBuildOutput,
                loadedAt = _solutionLoadedAt?.ToString("yyyy-MM-ddTHH:mm:ssZ")
            },
            workspace = new
            {
                indexed = true,
                cacheSize = _documentCache.Count
            },
            analyzersNeedingNewerCompiler = DescribeAnalyzersNeedingNewerCompiler(),
            capabilities = new
            {
                findReferences = true,
                findImplementations = true,
                codeFixProvider = true,
                symbolSearch = true,
                diagnostics = true
            },
            configuration = new
            {
                maxDiagnostics = _maxDiagnostics,
                timeoutSeconds = _timeoutSeconds,
                semanticCacheEnabled = Environment.GetEnvironmentVariable("ROSLYN_ENABLE_SEMANTIC_CACHE") != "false"
            }
        });
    }

    // Helper methods

    private List<List<string>> DetectCycles(Dictionary<string, List<string>> graph)
    {
        var cycles = new List<List<string>>();
        var visited = new HashSet<string>();
        var recursionStack = new HashSet<string>();

        foreach (var node in graph.Keys)
        {
            if (!visited.Contains(node))
            {
                DetectCyclesHelper(node, graph, visited, recursionStack, new List<string>(), cycles);
            }
        }

        return cycles;
    }

    private void DetectCyclesHelper(string node, Dictionary<string, List<string>> graph,
        HashSet<string> visited, HashSet<string> recursionStack, List<string> currentPath, List<List<string>> cycles)
    {
        visited.Add(node);
        recursionStack.Add(node);
        currentPath.Add(node);

        if (graph.ContainsKey(node))
        {
            foreach (var neighbor in graph[node])
            {
                if (!visited.Contains(neighbor))
                {
                    DetectCyclesHelper(neighbor, graph, visited, recursionStack, currentPath, cycles);
                }
                else if (recursionStack.Contains(neighbor))
                {
                    // Found a cycle
                    var cycleStart = currentPath.IndexOf(neighbor);
                    var cycle = currentPath.Skip(cycleStart).ToList();
                    cycle.Add(neighbor); // Complete the cycle
                    cycles.Add(cycle);
                }
            }
        }

        currentPath.RemoveAt(currentPath.Count - 1);
        recursionStack.Remove(node);
    }

    private string GenerateMermaidGraph(Dictionary<string, List<string>> graph)
    {
        var lines = new List<string> { "graph TD" };

        foreach (var kvp in graph)
        {
            var project = kvp.Key;
            var dependencies = kvp.Value;

            if (dependencies.Count == 0)
            {
                // Standalone project
                lines.Add($"  {SanitizeMermaidId(project)}[\"{project}\"]");
            }
            else
            {
                foreach (var dependency in dependencies)
                {
                    lines.Add($"  {SanitizeMermaidId(project)}[\"{project}\"] --> {SanitizeMermaidId(dependency)}[\"{dependency}\"]");
                }
            }
        }

        return string.Join("\n", lines);
    }

    private string SanitizeMermaidId(string name)
    {
        // Replace characters that aren't valid in Mermaid IDs
        return name.Replace(".", "_").Replace("-", "_").Replace(" ", "_");
    }

    private string GenerateInterfaceCode(string interfaceName, List<ISymbol> members, INamespaceSymbol? containingNamespace)
    {
        var sb = new System.Text.StringBuilder();

        // Add namespace
        if (containingNamespace != null && !containingNamespace.IsGlobalNamespace)
        {
            sb.AppendLine($"namespace {containingNamespace.ToDisplayString()}");
            sb.AppendLine("{");
        }

        // Add interface declaration
        var indent = containingNamespace != null && !containingNamespace.IsGlobalNamespace ? "    " : "";
        sb.AppendLine($"{indent}public interface {interfaceName}");
        sb.AppendLine($"{indent}{{");

        // Add members
        foreach (var member in members)
        {
            if (member is IMethodSymbol method)
            {
                var returnType = method.ReturnType.ToDisplayString();
                var parameters = string.Join(", ", method.Parameters.Select(p =>
                    $"{p.Type.ToDisplayString()} {p.Name}"));
                sb.AppendLine($"{indent}    {returnType} {method.Name}({parameters});");
            }
            else if (member is IPropertySymbol property)
            {
                var propertyType = property.Type.ToDisplayString();
                var accessors = new List<string>();
                if (property.GetMethod != null) accessors.Add("get;");
                if (property.SetMethod != null) accessors.Add("set;");
                sb.AppendLine($"{indent}    {propertyType} {property.Name} {{ {string.Join(" ", accessors)} }}");
            }
            else if (member is IEventSymbol eventSymbol)
            {
                var eventType = eventSymbol.Type.ToDisplayString();
                sb.AppendLine($"{indent}    event {eventType} {eventSymbol.Name};");
            }
        }

        sb.AppendLine($"{indent}}}");

        if (containingNamespace != null && !containingNamespace.IsGlobalNamespace)
        {
            sb.AppendLine("}");
        }

        return sb.ToString();
    }

    private void EnsureSolutionLoaded()
    {
        if (_solution == null)
        {
            throw new InvalidOperationException("No solution loaded. Call roslyn:load_solution first or set DOTNET_SOLUTION_PATH environment variable.");
        }
    }

    private void ClearWorkspaceCaches()
    {
        _documentCache.Clear();
        _compilationCache.Clear();
    }

    /// <summary>
    /// Reads a source file the way the workspace loaded it: a byte order mark sets the encoding,
    /// otherwise the text is read as UTF-8 if it is valid UTF-8, and in the system code page if not.
    /// </summary>
    /// <param name="path">The file to read.</param>
    /// <param name="checksumAlgorithm">The checksum algorithm of the document the text replaces.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The text, with the encoding it was read in.</returns>
    private static async Task<SourceText> ReadSourceTextAsync(string path, SourceHashAlgorithm checksumAlgorithm, CancellationToken ct = default)
    {
        var loader = new FileTextLoader(path, defaultEncoding: null);
        var textAndVersion = await loader.LoadTextAndVersionAsync(new LoadTextOptions(checksumAlgorithm), ct);
        return textAndVersion.Text;
    }

    /// <summary>
    /// Writes a source text to a file in the file's own encoding, so the file keeps its byte order
    /// mark, or its lack of one, and its code page.
    /// </summary>
    /// <param name="path">The file to write.</param>
    /// <param name="text">The text to write.</param>
    /// <param name="encoding">
    /// The encoding of the file as read from disk, or of the text it replaces. When <see langword="null"/>,
    /// the encoding of <paramref name="text"/>, and UTF-8 without a byte order mark if it has none.
    /// </param>
    /// <param name="ct">Cancels the write.</param>
    private static async Task WriteSourceTextAsync(string path, SourceText text, Encoding? encoding = null, CancellationToken ct = default)
    {
        encoding ??= text.Encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
        await using var writer = new StreamWriter(stream, encoding);
        text.Write(writer, ct);
    }

    /// <summary>
    /// Whether two texts would be written to the same bytes: same code page, and both with or
    /// both without a byte order mark.
    /// </summary>
    private static bool SameEncoding(SourceText first, SourceText second) =>
        (first.Encoding, second.Encoding) switch
        {
            (null, null) => true,
            ({ } a, { } b) => a.CodePage == b.CodePage && a.GetPreamble().Length == b.GetPreamble().Length,
            _ => false
        };

    private static bool IsVbFilePath(string? filePath) =>
        filePath?.EndsWith(".vb", StringComparison.OrdinalIgnoreCase) ?? false;

    private static bool IsVisualBasicDocument(Document document) =>
        document.Project.Language == LanguageNames.VisualBasic;

    private static bool IsCSharpDocument(Document document) =>
        document.Project.Language == LanguageNames.CSharp;

    private async Task<bool> IsVisualBasicFileAsync(string filePath)
    {
        try
        {
            var document = await GetDocumentAsync(filePath);
            return IsVisualBasicDocument(document);
        }
        catch (FileNotFoundException) when (IsVbFilePath(filePath))
        {
            return true;
        }
    }

    private object VbNotSupportedResponse(string toolName) =>
        CreateErrorResponse(
            ErrorCodes.VbNotSupported,
            $"'{toolName}' does not support VB.NET files. " +
            "Semantic and symbol-level tools work across both C# and VB.NET. " +
            "Syntax-level operations (refactoring, code generation) are C# only.");

    private async Task<object?> GetCSharpOnlyToolErrorAsync(string? filePath, string toolName)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        try
        {
            var document = await GetDocumentAsync(filePath);
            return IsVisualBasicDocument(document) ? VbNotSupportedResponse(toolName) : null;
        }
        catch (FileNotFoundException) when (IsVbFilePath(filePath))
        {
            return VbNotSupportedResponse(toolName);
        }
    }

    /// <summary>
    /// Gets the compilation for a project with source generators run.
    /// This is the sanctioned way to get a compilation inside RoslynService �
    /// MSBuildWorkspace.GetCompilationAsync() alone returns a pre-generator compilation,
    /// which causes phantom errors when code references generated members.
    ///
    /// Thread safety: tool calls are serialized through stdio so there are no concurrent
    /// cache misses in practice. ConcurrentDictionary is used for cheap lock-free reads.
    /// </summary>
    /// <summary>Test-only accessor for the loaded solution. Do not use outside tests.</summary>
    internal Solution? GetSolutionForTesting() => _solution;

    internal async Task<Compilation?> GetProjectCompilationAsync(Project project, CancellationToken cancellationToken = default)
    {
        if (_compilationCache.TryGetValue(project.Id, out var cached))
            return cached;

        var baseCompilation = await project.GetCompilationAsync(cancellationToken);
        if (baseCompilation == null) return null;

        // Roslyn 5+ MSBuildWorkspace already runs source generators inside GetCompilationAsync.
        // Detect this by checking for existing generated documents. If they exist, use the
        // workspace-provided compilation directly — re-running generators would duplicate all
        // generated member definitions and cause phantom CS0102/CS0111/CS0121/CS0229 errors.
        var existingGeneratedDocs = await project.GetSourceGeneratedDocumentsAsync(cancellationToken);
        if (existingGeneratedDocs.Any())
        {
            _compilationCache[project.Id] = baseCompilation;
            return baseCompilation;
        }

        var generators = project.AnalyzerReferences
            .SelectMany(ar => ar.GetGenerators(project.Language))
            .ToImmutableArray();

        if (generators.IsEmpty)
        {
            _compilationCache[project.Id] = baseCompilation;
            return baseCompilation;
        }

        try
        {
            var additionalTexts = project.AdditionalDocuments
                .Select(d => (AdditionalText)new AdditionalTextFile(d))
                .ToImmutableArray();

            GeneratorDriver? driver = project.Language switch
            {
                LanguageNames.CSharp when project.ParseOptions is CSharpParseOptions parseOptions =>
                    CSharpGeneratorDriver.Create(
                        generators,
                        additionalTexts,
                        parseOptions,
                        project.AnalyzerOptions.AnalyzerConfigOptionsProvider),

                LanguageNames.VisualBasic when project.ParseOptions is Microsoft.CodeAnalysis.VisualBasic.VisualBasicParseOptions parseOptions =>
                    Microsoft.CodeAnalysis.VisualBasic.VisualBasicGeneratorDriver.Create(
                        generators,
                        additionalTexts,
                        parseOptions,
                        project.AnalyzerOptions.AnalyzerConfigOptionsProvider),

                _ => null
            };

            if (driver == null)
            {
                _compilationCache[project.Id] = baseCompilation;
                return baseCompilation;
            }

            driver.RunGeneratorsAndUpdateCompilation(baseCompilation, out var updated, out _);
            _compilationCache[project.Id] = updated;
            return updated;
        }
        catch (Exception ex)
        {
            // A misbehaving generator must not break the entire server.
            Console.Error.WriteLine($"[Warning] Source generator failed for '{project.Name}': {ex.Message}");
            _compilationCache[project.Id] = baseCompilation;
            return baseCompilation;
        }
    }

    private Task<Document> GetDocumentAsync(string filePath)
    {
        // Check cache
        if (_documentCache.TryGetValue(filePath, out var cached))
            return Task.FromResult(cached);

        // Find document in solution
        var documents = _solution!.Projects.SelectMany(p => p.Documents).Where(d => d.FilePath != null).ToList();
        var document = CandidateFullPaths(filePath)
            .Select(candidate => documents.FirstOrDefault(d =>
                string.Equals(Path.GetFullPath(d.FilePath!), candidate, PathComparison)))
            .FirstOrDefault(d => d != null);

        if (document == null)
            throw new FileNotFoundException($"Document not found in solution: {filePath}");

        // Cache it
        var enableCache = Environment.GetEnvironmentVariable("ROSLYN_ENABLE_SEMANTIC_CACHE") != "false";
        if (enableCache)
        {
            _documentCache[filePath] = document;
        }

        return Task.FromResult(document);
    }

    /// <summary>
    /// The absolute paths a file path argument can mean, most likely first.
    /// </summary>
    /// <remarks>
    /// A relative path is tried against the working directory, then against the solution folder,
    /// which the paths in tool results are relative to.
    /// </remarks>
    private IEnumerable<string> CandidateFullPaths(string filePath)
    {
        yield return Path.GetFullPath(filePath);
        if (Path.IsPathFullyQualified(filePath))
            yield break;

        var solutionDirectory = Path.GetDirectoryName(_solution?.FilePath);
        if (!string.IsNullOrEmpty(solutionDirectory))
            yield return Path.GetFullPath(filePath, solutionDirectory);
    }

    private sealed record DocumentAnalysisContext(
        Document Document,
        SemanticModel SemanticModel,
        SyntaxTree SyntaxTree);

    private sealed record DocumentSyntaxContext(
        Document Document,
        SyntaxTree SyntaxTree);

    private async Task<(DocumentSyntaxContext? Context, object? Error)> GetDocumentSyntaxContextAsync(
        string filePath,
        int line,
        int column)
    {
        Document document;
        try
        {
            document = await GetDocumentAsync(filePath);
        }
        catch (FileNotFoundException)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.FileNotInSolution,
                $"File not found in solution: {filePath}",
                hint: "Check the file path or reload the solution",
                context: new { filePath }
            ));
        }

        var syntaxTree = await document.GetSyntaxTreeAsync();
        if (syntaxTree == null)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.AnalysisFailed,
                "Could not get syntax tree",
                context: new { filePath, line, column }
            ));
        }

        var positionError = ValidateLineColumn(syntaxTree, filePath, line, column);
        if (positionError != null)
            return (null, positionError);

        return (new DocumentSyntaxContext(document, syntaxTree), null);
    }

    private async Task<(DocumentAnalysisContext? Context, object? Error)> GetDocumentAnalysisContextAsync(
        string filePath,
        int line,
        int column)
    {
        Document document;
        try
        {
            document = await GetDocumentAsync(filePath);
        }
        catch (FileNotFoundException)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.FileNotInSolution,
                $"File not found in solution: {filePath}",
                hint: "Check the file path or reload the solution",
                context: new { filePath }
            ));
        }

        var semanticModel = await document.GetSemanticModelAsync();
        if (semanticModel == null)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.AnalysisFailed,
                "Could not get semantic model",
                hint: "Check for syntax errors with get_diagnostics",
                context: new { filePath, line, column }
            ));
        }

        var syntaxTree = await document.GetSyntaxTreeAsync();
        if (syntaxTree == null)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.AnalysisFailed,
                "Could not get syntax tree",
                context: new { filePath, line, column }
            ));
        }

        var positionError = ValidateLineColumn(syntaxTree, filePath, line, column);
        if (positionError != null)
            return (null, positionError);

        return (new DocumentAnalysisContext(document, semanticModel, syntaxTree), null);
    }

    private object? ValidateLineColumn(SyntaxTree syntaxTree, string filePath, int line, int column)
    {
        var text = syntaxTree.GetText();
        if (line < 0 || line >= text.Lines.Count)
        {
            return CreateErrorResponse(
                ErrorCodes.InvalidParameter,
                $"Line {line} is outside the document range.",
                hint: $"Use a line between 0 and {Math.Max(0, text.Lines.Count - 1)}.",
                context: new { filePath, line, column, lineCount = text.Lines.Count }
            );
        }

        if (column < 0)
        {
            return CreateErrorResponse(
                ErrorCodes.InvalidParameter,
                $"Column {column} is outside the document line range.",
                hint: $"Use a column of 0 or greater for line {line}.",
                context: new { filePath, line, column }
            );
        }

        return null;
    }

    private int GetPosition(SyntaxTree syntaxTree, int line, int column)
    {
        var text = syntaxTree.GetText();
        var sourceLine = text.Lines[line];
        var normalizedColumn = Math.Min(column, sourceLine.End - sourceLine.Start);
        var linePosition = new Microsoft.CodeAnalysis.Text.LinePosition(line, normalizedColumn);
        return text.Lines.GetPosition(linePosition);
    }

    private (int StartPosition, int? EndPosition) GetPositionRange(
        SyntaxTree syntaxTree,
        int line,
        int column,
        int? endLine,
        int? endColumn)
    {
        var startPosition = GetPosition(syntaxTree, line, column);
        var endPosition = endLine.HasValue && endColumn.HasValue
            ? GetPosition(syntaxTree, endLine.Value, endColumn.Value)
            : (int?)null;

        return (startPosition, endPosition);
    }

    private (ISymbol? Symbol, object? Error) ResolveSymbolAtPosition(
        DocumentAnalysisContext context,
        string filePath,
        int line,
        int column,
        string hint = "Try adjusting the line/column or use search_symbols to find symbols by name")
    {
        var position = GetPosition(context.SyntaxTree, line, column);
        var token = context.SyntaxTree.GetRoot().FindToken(position);
        var node = token.Parent;

        if (node == null)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.SymbolNotFound,
                "No symbol found at position",
                hint: hint,
                context: new { filePath, line, column }
            ));
        }

        var symbolInfo = context.SemanticModel.GetSymbolInfo(node);
        var symbol = symbolInfo.Symbol ?? context.SemanticModel.GetDeclaredSymbol(node);

        if (symbol == null)
        {
            return (null, CreateErrorResponse(
                ErrorCodes.SymbolNotFound,
                "No symbol found at position",
                hint: hint,
                context: new { filePath, line, column, tokenText = token.Text, nodeKind = node.RawKind.ToString() }
            ));
        }

        return (symbol, null);
    }

    private (ISymbol? symbol, object debugInfo) TryFindSymbolForRename(
        SyntaxTree syntaxTree,
        SemanticModel semanticModel,
        int position,
        int line,
        int column)
    {
        var token = syntaxTree.GetRoot().FindToken(position);
        var debugInfo = new Dictionary<string, object>
        {
            ["requestedPosition"] = new { line, column },
            ["tokenFound"] = token.Text,
            ["tokenKind"] = token.RawKind.ToString(),
            ["tokenSpan"] = new { start = token.SpanStart, end = token.Span.End }
        };

        // Strategy 1: Try current token's parent node
        var node = token.Parent;
        if (node != null)
        {
            debugInfo["nodeKind"] = node.RawKind.ToString();
            debugInfo["nodeText"] = node.ToString().Length > 50 ? node.ToString().Substring(0, 50) + "..." : node.ToString();

            // Try GetDeclaredSymbol first (for declarations)
            var symbol = semanticModel.GetDeclaredSymbol(node);
            if (symbol != null)
            {
                debugInfo["foundVia"] = "GetDeclaredSymbol on immediate node";
                return (symbol, debugInfo);
            }

            // Try GetSymbolInfo (for references)
            var symbolInfo = semanticModel.GetSymbolInfo(node);
            if (symbolInfo.Symbol != null)
            {
                debugInfo["foundVia"] = "GetSymbolInfo on immediate node";
                return (symbolInfo.Symbol, debugInfo);
            }
        }

        // Strategy 2: Walk up the tree to find a declaration or identifier node
        var currentNode = node;
        int walkCount = 0;
        while (currentNode != null && walkCount < 5)
        {
            walkCount++;

            // Check if this is a named declaration
            var declaredSymbol = semanticModel.GetDeclaredSymbol(currentNode);
            if (declaredSymbol != null)
            {
                debugInfo["foundVia"] = $"GetDeclaredSymbol after walking up {walkCount} levels";
                debugInfo["foundNodeKind"] = currentNode.RawKind.ToString();
                return (declaredSymbol, debugInfo);
            }

            // Check symbol info
            var symbolInfo = semanticModel.GetSymbolInfo(currentNode);
            if (symbolInfo.Symbol != null)
            {
                debugInfo["foundVia"] = $"GetSymbolInfo after walking up {walkCount} levels";
                debugInfo["foundNodeKind"] = currentNode.RawKind.ToString();
                return (symbolInfo.Symbol, debugInfo);
            }

            currentNode = currentNode.Parent;
        }

        // Strategy 3: Try positions �1 character
        var text = syntaxTree.GetText();
        var positions = new[] { position - 1, position + 1 };

        foreach (var tryPos in positions)
        {
            if (tryPos < 0 || tryPos >= text.Length)
                continue;

            var tryToken = syntaxTree.GetRoot().FindToken(tryPos);
            var tryNode = tryToken.Parent;

            if (tryNode == null)
                continue;

            var symbol = semanticModel.GetDeclaredSymbol(tryNode) ??
                         semanticModel.GetSymbolInfo(tryNode).Symbol;

            if (symbol != null)
            {
                debugInfo["foundVia"] = $"Trying adjacent position {tryPos}";
                debugInfo["suggestedColumn"] = column + (tryPos - position);
                return (symbol, debugInfo);
            }
        }

        // No symbol found
        debugInfo["attemptedStrategies"] = new[]
        {
            "GetDeclaredSymbol on token.Parent",
            "GetSymbolInfo on token.Parent",
            "Walk up syntax tree (5 levels)",
            "Try positions �1 character"
        };

        debugInfo["suggestion"] = token.Text.Length > 0
            ? $"Try positioning cursor at the start of '{token.Text}' (column {column - token.Span.Start})"
            : "Try positioning cursor on an identifier";

        return (null, debugInfo);
    }

    private async Task<object> FormatSymbolInfoAsync(ISymbol symbol)
    {
        var location = (await GetSourceLocationsAsync(symbol)).FirstOrDefault();
        var lineSpan = location?.GetLineSpan();

        var result = new Dictionary<string, object?>
        {
            ["name"] = symbol.Name,
            ["kind"] = symbol.Kind.ToString(),
            ["fullyQualifiedName"] = QualifiedName(symbol),
            ["containingType"] = symbol.ContainingType?.ToDisplayString(),
            ["containingNamespace"] = symbol.ContainingNamespace?.ToDisplayString(),
            ["assembly"] = symbol.ContainingAssembly?.Name,
            ["isStatic"] = symbol.IsStatic,
            ["isAbstract"] = symbol.IsAbstract,
            ["isVirtual"] = symbol.IsVirtual,
            ["accessibility"] = symbol.DeclaredAccessibility.ToString(),
            ["documentation"] = symbol.GetDocumentationCommentXml(),
        };

        if (lineSpan.HasValue)
        {
            result["location"] = new
            {
                filePath = FormatPath(lineSpan.Value.Path),
                line = lineSpan.Value.StartLinePosition.Line,
                column = lineSpan.Value.StartLinePosition.Character
            };
        }

        // Type-specific properties
        if (symbol is INamedTypeSymbol typeSymbol)
        {
            result["typeKind"] = typeSymbol.TypeKind.ToString();
            result["isGenericType"] = typeSymbol.IsGenericType;
            result["baseType"] = typeSymbol.BaseType?.Name;
            result["interfaces"] = typeSymbol.Interfaces.Select(i => i.Name).ToList();
        }
        else if (symbol is IMethodSymbol methodSymbol)
        {
            result["returnType"] = methodSymbol.ReturnType.ToDisplayString();
            result["parameters"] = methodSymbol.Parameters.Select(p => new
            {
                name = p.Name,
                type = p.Type.ToDisplayString()
            }).ToList();
            result["isAsync"] = methodSymbol.IsAsync;
            result["isExtensionMethod"] = methodSymbol.IsExtensionMethod;
        }
        else if (symbol is IPropertySymbol propertySymbol)
        {
            result["propertyType"] = propertySymbol.Type.ToDisplayString();
            result["isReadOnly"] = propertySymbol.IsReadOnly;
            result["isWriteOnly"] = propertySymbol.IsWriteOnly;
        }
        else if (symbol is IFieldSymbol fieldSymbol)
        {
            result["fieldType"] = fieldSymbol.Type.ToDisplayString();
            result["isConst"] = fieldSymbol.IsConst;
            result["isReadOnly"] = fieldSymbol.IsReadOnly;
        }

        return result;
    }

    public async Task<object> SemanticQueryAsync(
        List<string>? kinds,
        bool? isAsync,
        string? namespaceFilter,
        string? accessibility,
        bool? isStatic,
        string? type,
        string? returnType,
        List<string>? attributes,
        List<string>? parameterIncludes,
        List<string>? parameterExcludes,
        int? maxResults)
    {
        EnsureSolutionLoaded();

        var results = new List<object>();
        var maxResultsToReturn = maxResults ?? 100;

        // Statistics for summary
        var countByKind = new Dictionary<string, int>();

        foreach (var project in _solution!.Projects)
        {
            if (results.Count >= maxResultsToReturn)
                break;

            var compilation = await GetProjectCompilationAsync(project);
            if (compilation == null) continue;

            // Get all symbols in the project
            var allSymbols = compilation.GetSymbolsWithName(_ => true, SymbolFilter.All);

            foreach (var symbol in allSymbols)
            {
                if (results.Count >= maxResultsToReturn)
                    break;

                // Skip compiler-generated
                if (symbol.IsImplicitlyDeclared || !symbol.Locations.Any(loc => loc.IsInSource))
                    continue;

                // Filter by kind
                if (kinds != null && kinds.Count > 0)
                {
                    bool kindMatches = false;

                    if (symbol is INamedTypeSymbol namedType)
                    {
                        // For type symbols, check TypeKind
                        kindMatches = kinds.Any(k => namedType.TypeKind.ToString().Equals(k, StringComparison.OrdinalIgnoreCase));
                    }
                    else
                    {
                        // For other symbols, check SymbolKind
                        kindMatches = kinds.Any(k => symbol.Kind.ToString().Equals(k, StringComparison.OrdinalIgnoreCase));
                    }

                    if (!kindMatches)
                        continue;
                }

                // Filter by namespace
                if (!string.IsNullOrEmpty(namespaceFilter))
                {
                    var symbolNamespace = symbol.ContainingNamespace?.ToDisplayString() ?? "";
                    if (!MatchesGlobPattern(symbolNamespace, namespaceFilter))
                        continue;
                }

                // Filter by accessibility
                if (!string.IsNullOrEmpty(accessibility))
                {
                    if (!symbol.DeclaredAccessibility.ToString().Equals(accessibility, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                // Filter by static
                if (isStatic.HasValue && symbol.IsStatic != isStatic.Value)
                    continue;

                // Filter by attributes
                if (attributes != null && attributes.Count > 0)
                {
                    var symbolAttributes = symbol.GetAttributes();
                    bool hasAllAttributes = attributes.All(attrName =>
                        symbolAttributes.Any(attr =>
                            attr.AttributeClass?.Name.Equals(attrName, StringComparison.OrdinalIgnoreCase) == true ||
                            attr.AttributeClass?.ToDisplayString().Equals(attrName, StringComparison.OrdinalIgnoreCase) == true));

                    if (!hasAllAttributes)
                        continue;
                }

                // Symbol-specific filtering
                bool matches = true;

                if (symbol is IMethodSymbol methodSymbol)
                {
                    // Filter by async
                    if (isAsync.HasValue && methodSymbol.IsAsync != isAsync.Value)
                        matches = false;

                    // Filter by return type
                    if (!string.IsNullOrEmpty(returnType) && !methodSymbol.ReturnType.ToDisplayString().Contains(returnType, StringComparison.OrdinalIgnoreCase))
                        matches = false;

                    // Filter by parameters
                    if (parameterIncludes != null && parameterIncludes.Count > 0)
                    {
                        var paramTypes = methodSymbol.Parameters.Select(p => p.Type.ToDisplayString()).ToList();
                        bool hasAllIncludes = parameterIncludes.All(include =>
                            paramTypes.Any(pt => pt.Contains(include, StringComparison.OrdinalIgnoreCase)));

                        if (!hasAllIncludes)
                            matches = false;
                    }

                    if (parameterExcludes != null && parameterExcludes.Count > 0)
                    {
                        var paramTypes = methodSymbol.Parameters.Select(p => p.Type.ToDisplayString()).ToList();
                        bool hasAnyExclude = parameterExcludes.Any(exclude =>
                            paramTypes.Any(pt => pt.Contains(exclude, StringComparison.OrdinalIgnoreCase)));

                        if (hasAnyExclude)
                            matches = false;
                    }
                }
                else if (symbol is IPropertySymbol propertySymbol)
                {
                    // Filter by type
                    if (!string.IsNullOrEmpty(type) && !propertySymbol.Type.ToDisplayString().Contains(type, StringComparison.OrdinalIgnoreCase))
                        matches = false;
                }
                else if (symbol is IFieldSymbol fieldSymbol)
                {
                    // Filter by type
                    if (!string.IsNullOrEmpty(type) && !fieldSymbol.Type.ToDisplayString().Contains(type, StringComparison.OrdinalIgnoreCase))
                        matches = false;
                }

                if (!matches)
                    continue;

                // Add to results
                var location = symbol.Locations.FirstOrDefault(loc => loc.IsInSource);
                if (location == null) continue;

                var lineSpan = location.GetLineSpan();
                var symbolKind = symbol is INamedTypeSymbol nt ? nt.TypeKind.ToString() : symbol.Kind.ToString();

                countByKind[symbolKind] = countByKind.GetValueOrDefault(symbolKind) + 1;

                var result = new Dictionary<string, object>
                {
                    ["name"] = symbol.Name,
                    ["fullyQualifiedName"] = QualifiedName(symbol),
                    ["kind"] = symbolKind,
                    ["accessibility"] = symbol.DeclaredAccessibility.ToString(),
                    ["isStatic"] = symbol.IsStatic,
                    ["containingType"] = symbol.ContainingType?.ToDisplayString() ?? "",
                    ["containingNamespace"] = symbol.ContainingNamespace?.ToDisplayString() ?? "",
                    ["location"] = new
                    {
                        filePath = FormatPath(lineSpan.Path),
                        line = lineSpan.StartLinePosition.Line,
                        column = lineSpan.StartLinePosition.Character
                    }
                };

                // Add symbol-specific details
                if (symbol is IMethodSymbol ms)
                {
                    result["isAsync"] = ms.IsAsync;
                    result["returnType"] = ms.ReturnType.ToDisplayString();
                    result["parameters"] = ms.Parameters.Select(p => new
                    {
                        name = p.Name,
                        type = p.Type.ToDisplayString()
                    }).ToList();
                }
                else if (symbol is IPropertySymbol ps)
                {
                    result["propertyType"] = ps.Type.ToDisplayString();
                    result["isReadOnly"] = ps.IsReadOnly;
                }
                else if (symbol is IFieldSymbol fs)
                {
                    result["fieldType"] = fs.Type.ToDisplayString();
                    result["isConst"] = fs.IsConst;
                    result["isReadOnly"] = fs.IsReadOnly;
                }

                results.Add(result);
            }
        }

        return CreateSuccessResponse(
            data: new
            {
                countByKind,
                results
            },
            suggestedNextTools: new[]
            {
                "get_symbol_info for detailed info on a result",
                "find_references to see usages"
            },
            totalCount: results.Count,
            returnedCount: results.Count
        );
    }

    private async Task<object> FormatTypeInfoAsync(INamedTypeSymbol typeSymbol)
    {
        var location = (await GetSourceLocationsAsync(typeSymbol)).FirstOrDefault();
        var lineSpan = location?.GetLineSpan();

        return new
        {
            name = typeSymbol.ToDisplayString(),
            kind = typeSymbol.TypeKind.ToString(),
            isAbstract = typeSymbol.IsAbstract,
            location = lineSpan.HasValue ? new
            {
                filePath = FormatPath(lineSpan.Value.Path),
                line = lineSpan.Value.StartLinePosition.Line,
                column = lineSpan.Value.StartLinePosition.Character
            } : null
        };
    }

    /// <summary>
    /// Checks if a type implements common framework interfaces that indicate it's used by the framework
    /// (e.g., via Dependency Injection, hosted services, middleware, etc.)
    /// </summary>
    private bool ImplementsFrameworkInterface(INamedTypeSymbol typeSymbol)
    {
        // Common framework interfaces that indicate a class is used via DI or framework mechanisms
        var frameworkInterfaces = new[]
        {
            // ASP.NET Core / .NET Core
            "Microsoft.Extensions.Hosting.IHostedService",
            "Microsoft.Extensions.Hosting.BackgroundService",
            "Microsoft.AspNetCore.Mvc.Filters.IActionFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IAsyncActionFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IAuthorizationFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IAsyncAuthorizationFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IResourceFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IAsyncResourceFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IExceptionFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IAsyncExceptionFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IResultFilter",
            "Microsoft.AspNetCore.Mvc.Filters.IAsyncResultFilter",
            "Microsoft.AspNetCore.Builder.IMiddleware",
            "Microsoft.AspNetCore.Mvc.IActionResult",
            "Microsoft.AspNetCore.Mvc.IUrlHelper",
            "Microsoft.AspNetCore.Mvc.ModelBinding.IModelBinder",
            "Microsoft.AspNetCore.Mvc.ModelBinding.IValueProvider",

            // Entity Framework
            "Microsoft.EntityFrameworkCore.DbContext",
            "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration",

            // MediatR
            "MediatR.IRequestHandler",
            "MediatR.INotificationHandler",
            "MediatR.IPipelineBehavior",

            // FluentValidation
            "FluentValidation.IValidator",

            // AutoMapper
            "AutoMapper.Profile",

            // Generic patterns
            "System.IDisposable",
            "System.IAsyncDisposable"
        };

        // Check if type implements any of these interfaces
        var allInterfaces = typeSymbol.AllInterfaces;
        foreach (var iface in allInterfaces)
        {
            var fullName = iface.ToDisplayString();
            foreach (var frameworkInterface in frameworkInterfaces)
            {
                if (fullName.Contains(frameworkInterface, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        // Check base types (for abstract base classes like BackgroundService)
        var baseType = typeSymbol.BaseType;
        while (baseType != null)
        {
            var baseTypeName = baseType.ToDisplayString();
            foreach (var frameworkInterface in frameworkInterfaces)
            {
                if (baseTypeName.Contains(frameworkInterface, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            baseType = baseType.BaseType;
        }

        return false;
    }

    /// <summary>
    /// Checks if a type has common framework attributes that indicate it's discovered/used by the framework
    /// </summary>
    private bool HasFrameworkAttribute(INamedTypeSymbol typeSymbol)
    {
        // Common framework attributes that indicate a class is discovered by the framework
        var frameworkAttributes = new[]
        {
            // ASP.NET Core
            "ApiController",
            "Controller",
            "Route",
            "Authorize",
            "ApiExplorerSettings",
            "ServiceFilter",
            "TypeFilter",

            // Testing frameworks
            "TestClass",
            "TestFixture",
            "Collection",
            "Trait",

            // Serialization
            "DataContract",
            "JsonConverter",
            "XmlRoot",

            // MEF / Composition
            "Export",
            "Import",
            "PartCreationPolicy"
        };

        var attributes = typeSymbol.GetAttributes();
        foreach (var attribute in attributes)
        {
            var attributeName = attribute.AttributeClass?.Name ?? "";
            foreach (var frameworkAttr in frameworkAttributes)
            {
                if (attributeName.Contains(frameworkAttr, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
