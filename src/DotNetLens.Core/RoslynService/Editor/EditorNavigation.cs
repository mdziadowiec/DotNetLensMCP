using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace DotNetLensMcp;

// Hover, document and workspace symbols, implementations and call hierarchy for editor front-ends.
// Like the other editor queries, these report "nothing here" as an empty result or null.
public partial class RoslynService
{
    private const int MaxWorkspaceSymbols = 100;

    // The declaration as the editor shows it: "int Calculator.Add(int a, int b)" in C#,
    // "Function Calculator.Add(a As Integer, b As Integer) As Integer" in Visual Basic.
    private static readonly SymbolDisplayFormat HoverFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeRef
            | SymbolDisplayMemberOptions.IncludeConstantValue,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword
            | SymbolDisplayKindOptions.IncludeMemberKeyword
            | SymbolDisplayKindOptions.IncludeNamespaceKeyword,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType
            | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeParamsRefOut
            | SymbolDisplayParameterOptions.IncludeDefaultValue
            | SymbolDisplayParameterOptions.IncludeExtensionThis,
        localOptions: SymbolDisplayLocalOptions.IncludeType | SymbolDisplayLocalOptions.IncludeConstantValue,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    // A member's signature in an outline: "Add(int a, int b) : int" reads as "int Add(int a, int b)".
    private static readonly SymbolDisplayFormat SignatureFormat = new(
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// Gets the declaration and documentation summary of the symbol at a position.
    /// </summary>
    /// <returns><see langword="null"/> when the file is unknown or the position is not on a symbol.</returns>
    public async Task<EditorHover?> GetHoverAsync(string filePath, int line, int character, CancellationToken ct = default)
    {
        var found = await TryResolveEditorSymbolAtAsync(filePath, line, character, ct);
        if (found == null)
            return null;

        var (symbol, token, semanticModel) = found;
        var language = semanticModel.Language == LanguageNames.VisualBasic ? "vb" : "csharp";
        var markdown = new StringBuilder()
            .Append("```").AppendLine(language)
            .Append(HoverPrefix(symbol))
            .AppendLine(symbol.ToMinimalDisplayString(semanticModel, token.SpanStart, HoverFormat))
            .Append("```");

        var summary = DocumentationSummary(symbol, ct)
            ?? DocumentationSummary(await ToSourceDefinitionAsync(symbol, ct), ct);
        if (summary != null)
            markdown.AppendLine().AppendLine().Append(summary);

        return new EditorHover(markdown.ToString(), ToEditorRange(Location.Create(token.SyntaxTree!, token.Span)));
    }

    /// <summary>
    /// Gets the namespaces, types and members declared in one document, nested as in the source.
    /// </summary>
    /// <returns>An empty list when the file is not in the solution.</returns>
    public async Task<IReadOnlyList<EditorSymbol>> GetDocumentSymbolsAsync(string filePath, CancellationToken ct = default)
    {
        var document = await TryGetEditorDocumentAsync(filePath);
        if (document == null)
            return [];

        var root = await document.GetSyntaxRootAsync(ct);
        var semanticModel = await document.GetSemanticModelAsync(ct);
        if (root == null || semanticModel == null)
            return [];

        return DeclaredSymbolsIn(root, semanticModel, parent: null, ct);
    }

    /// <summary>
    /// Finds the source types and members whose names match <paramref name="query"/>.
    /// </summary>
    /// <returns>
    /// Up to 100 symbols: exact names first, then names that start with the query, then the others.
    /// Each declaration is listed once, also in a project with several target frameworks.
    /// </returns>
    public async Task<IReadOnlyList<EditorSymbolLocation>> FindWorkspaceSymbolsAsync(string query, CancellationToken ct = default)
    {
        if (_solution == null || string.IsNullOrWhiteSpace(query))
            return [];

        using var timeout = CreateTimeoutCts();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var symbols = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(
            _solution, query.Trim(), SymbolFilter.TypeAndMember, linked.Token);

        return symbols
            .Where(s => !s.IsImplicitlyDeclared)
            .Select(s => (Symbol: s, Kind: EditorKindOf(s)))
            .Where(s => s.Kind != null)
            .SelectMany(s => s.Symbol.Locations
                .Where(l => l.IsInSource)
                .Select(l => new EditorSymbolLocation(s.Symbol.Name, s.Kind!.Value, ContainerNameOf(s.Symbol), ToEditorRange(l))))
            .Distinct()
            .OrderBy(s => NameMatchRank(s.Name, query.Trim()))
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Range.FilePath, StringComparer.Ordinal)
            .ThenBy(s => s.Range.StartLine)
            .Take(MaxWorkspaceSymbols)
            .ToList();
    }

    /// <summary>
    /// Finds the in-source implementations of the symbol at a position.
    /// </summary>
    /// <returns>
    /// For an interface, the types that implement it; for a class, itself and the classes derived
    /// from it; for an interface, abstract or virtual member, the members that implement or override
    /// it, and a virtual member itself; for any other symbol, its declaration. Empty when no symbol
    /// is at the position.
    /// </returns>
    public async Task<IReadOnlyList<EditorRange>> FindImplementationRangesAsync(string filePath, int line, int character, CancellationToken ct = default)
    {
        var found = await TryResolveEditorSymbolAtAsync(filePath, line, character, ct);
        if (found == null)
            return [];

        using var timeout = CreateTimeoutCts();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var symbol = found.Symbol.OriginalDefinition;
        var isInterfaceOrMember = symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface }
            || symbol.ContainingType is { TypeKind: TypeKind.Interface };

        var implementations = new List<ISymbol>();
        if (!isInterfaceOrMember && !symbol.IsAbstract)
            implementations.Add(symbol);

        switch (symbol)
        {
            case INamedTypeSymbol { TypeKind: TypeKind.Interface }:
                implementations.AddRange(await SymbolFinder.FindImplementationsAsync(symbol, _solution!, cancellationToken: linked.Token));
                break;
            case INamedTypeSymbol { TypeKind: TypeKind.Class } type:
                implementations.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, _solution!, transitive: true, cancellationToken: linked.Token));
                break;
            case IMethodSymbol or IPropertySymbol or IEventSymbol when isInterfaceOrMember:
                implementations.AddRange(await SymbolFinder.FindImplementationsAsync(symbol, _solution!, cancellationToken: linked.Token));
                break;
            case IMethodSymbol or IPropertySymbol or IEventSymbol when symbol.IsAbstract || symbol.IsVirtual || symbol.IsOverride:
                implementations.AddRange(await SymbolFinder.FindOverridesAsync(symbol, _solution!, cancellationToken: linked.Token));
                break;
        }

        var ranges = new List<EditorRange>();
        foreach (var implementation in implementations)
            ranges.AddRange((await GetSourceLocationsAsync(implementation, linked.Token)).Select(ToEditorRange));

        return SortRanges(ranges);
    }

    /// <summary>
    /// Gets the call hierarchy item of the method, constructor, property or event at a position.
    /// </summary>
    /// <returns>One item; empty for any other symbol, or one declared outside the solution.</returns>
    public async Task<IReadOnlyList<EditorCallHierarchyItem>> PrepareCallHierarchyAsync(string filePath, int line, int character, CancellationToken ct = default)
    {
        var callable = await TryResolveCallableAtAsync(filePath, line, character, ct);
        if (callable == null)
            return [];

        var item = await CallHierarchyItemOfAsync(callable, ct);
        return item == null ? [] : [item];
    }

    /// <summary>
    /// Finds the in-source members that call the member at a position.
    /// </summary>
    /// <returns>
    /// One entry per calling member, with its call sites; calls through an interface or base member
    /// count. Empty when no method, constructor, property or event is at the position.
    /// </returns>
    public async Task<IReadOnlyList<EditorCall>> GetIncomingCallSitesAsync(string filePath, int line, int character, CancellationToken ct = default)
    {
        var callable = await TryResolveCallableAtAsync(filePath, line, character, ct);
        if (callable == null)
            return [];

        using var timeout = CreateTimeoutCts();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var calls = new CallCollector();
        foreach (var caller in await SymbolFinder.FindCallersAsync(callable, _solution!, linked.Token))
        {
            var item = await CallHierarchyItemOfAsync(EnclosingMember(caller.CallingSymbol), linked.Token);
            if (item != null)
                calls.Add(item, caller.Locations.Where(l => l.IsInSource).Select(ToEditorRange));
        }

        return calls.ToList();
    }

    /// <summary>
    /// Finds the in-source methods, constructors, properties and events that the member at a position calls.
    /// </summary>
    /// <returns>
    /// One entry per called member, with the call sites in the member's body, also inside lambdas.
    /// Members declared outside the solution are left out.
    /// </returns>
    public async Task<IReadOnlyList<EditorCall>> GetOutgoingCallSitesAsync(string filePath, int line, int character, CancellationToken ct = default)
    {
        var callable = await TryResolveCallableAtAsync(filePath, line, character, ct);
        if (callable == null)
            return [];

        var source = await ToSourceDefinitionAsync(callable, ct);
        var calls = new CallCollector();
        foreach (var reference in source.DeclaringSyntaxReferences)
        {
            var declaration = WholeDeclaration(await reference.GetSyntaxAsync(ct));
            var document = _solution!.GetDocument(declaration.SyntaxTree);
            var semanticModel = document == null ? null : await document.GetSemanticModelAsync(ct);
            if (semanticModel == null)
                continue;

            foreach (var node in declaration.DescendantNodes())
            {
                ct.ThrowIfCancellationRequested();
                ISymbol? target = semanticModel.GetOperation(node, ct) switch
                {
                    IInvocationOperation invocation => invocation.TargetMethod,
                    IObjectCreationOperation creation => creation.Constructor,
                    IMethodReferenceOperation method => method.Method,
                    IPropertyReferenceOperation property => property.Property,
                    IEventReferenceOperation @event => @event.Event,
                    _ => null,
                };
                if (target == null || CallableOf(target) is not { } called)
                    continue;

                var item = await CallHierarchyItemOfAsync(called, ct);
                if (item != null)
                    calls.Add(item, [ToEditorRange(Location.Create(node.SyntaxTree, node.Span))]);
            }
        }

        return calls.ToList();
    }

    /// <summary>
    /// The symbol at a position, the token it is on, and the semantic model of its document.
    /// </summary>
    private sealed record EditorSymbolAt(ISymbol Symbol, SyntaxToken Token, SemanticModel SemanticModel);

    private async Task<EditorSymbolAt?> TryResolveEditorSymbolAtAsync(string filePath, int line, int character, CancellationToken ct)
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
        return symbol == null ? null : new EditorSymbolAt(symbol, token, semanticModel);
    }

    private async Task<ISymbol?> TryResolveEditorSymbolAsync(string filePath, int line, int character, CancellationToken ct) =>
        (await TryResolveEditorSymbolAtAsync(filePath, line, character, ct))?.Symbol;

    private async Task<ISymbol?> TryResolveCallableAtAsync(string filePath, int line, int character, CancellationToken ct)
    {
        var found = await TryResolveEditorSymbolAtAsync(filePath, line, character, ct);
        return found == null ? null : CallableOf(found.Symbol);
    }

    /// <summary>
    /// Returns the member a call hierarchy shows for <paramref name="symbol"/>: the property or event
    /// of an accessor, the declared form of an extension method or generic instance, or
    /// <see langword="null"/> when it is not a method, constructor, property or event.
    /// </summary>
    private static ISymbol? CallableOf(ISymbol symbol)
    {
        symbol = symbol switch
        {
            IMethodSymbol { AssociatedSymbol: IPropertySymbol or IEventSymbol } accessor => accessor.AssociatedSymbol!,
            IMethodSymbol { ReducedFrom: { } extension } => extension,
            _ => symbol,
        };
        symbol = symbol.OriginalDefinition;

        return symbol switch
        {
            IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction or MethodKind.DelegateInvoke } => null,
            IMethodSymbol or IPropertySymbol or IEventSymbol => symbol,
            _ => null,
        };
    }

    // A call inside a lambda or local function belongs to the member that contains it.
    private static ISymbol EnclosingMember(ISymbol symbol)
    {
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } && symbol.ContainingSymbol != null)
            symbol = symbol.ContainingSymbol;
        return CallableOf(symbol) ?? symbol;
    }

    private async Task<EditorCallHierarchyItem?> CallHierarchyItemOfAsync(ISymbol symbol, CancellationToken ct)
    {
        if (EditorKindOf(symbol) is not { } kind)
            return null;

        var source = await ToSourceDefinitionAsync(symbol, ct);
        var location = source.Locations.FirstOrDefault(l => l.IsInSource);
        if (location == null)
            return null;

        var declaration = source.DeclaringSyntaxReferences.FirstOrDefault(r => r.SyntaxTree == location.SourceTree);
        var range = declaration == null
            ? location
            : Location.Create(location.SourceTree!, WholeDeclaration(await declaration.GetSyntaxAsync(ct)).Span);

        var name = source is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor }
            ? source.ContainingType.Name
            : source.Name;
        return new EditorCallHierarchyItem(name, kind, ContainerNameOf(source), ToEditorRange(range), ToEditorRange(location));
    }

    /// <summary>
    /// Collects calls by member: each member once, with every call site once, also when a project
    /// with several target frameworks finds the same call once per target.
    /// </summary>
    private sealed class CallCollector
    {
        private readonly Dictionary<EditorRange, (EditorCallHierarchyItem Item, HashSet<EditorRange> Sites)> _calls = [];

        public void Add(EditorCallHierarchyItem item, IEnumerable<EditorRange> sites)
        {
            if (!_calls.TryGetValue(item.SelectionRange, out var entry))
            {
                entry = (item, []);
                _calls[item.SelectionRange] = entry;
            }

            entry.Sites.UnionWith(sites);
        }

        public IReadOnlyList<EditorCall> ToList() =>
            _calls.Values
                .OrderBy(c => c.Item.SelectionRange.FilePath, StringComparer.Ordinal)
                .ThenBy(c => c.Item.SelectionRange.StartLine)
                .ThenBy(c => c.Item.SelectionRange.StartCharacter)
                .Select(c => new EditorCall(c.Item, SortRanges(c.Sites)))
                .ToList();
    }

    private static List<EditorSymbol> DeclaredSymbolsIn(SyntaxNode node, SemanticModel semanticModel, ISymbol? parent, CancellationToken ct)
    {
        var symbols = new List<EditorSymbol>();
        foreach (var child in node.ChildNodes())
        {
            ct.ThrowIfCancellationRequested();
            var declared = semanticModel.GetDeclaredSymbol(child, ct);

            // A Visual Basic block and its first statement both declare the block's symbol.
            if (declared != null && SymbolEqualityComparer.Default.Equals(declared, parent))
                continue;

            if (declared == null || declared.IsImplicitlyDeclared)
            {
                symbols.AddRange(DeclaredSymbolsIn(child, semanticModel, parent, ct));
                continue;
            }

            // Locals, parameters, type parameters, accessors and local functions are not listed,
            // and nothing inside them is.
            if (EditorKindOf(declared) is not { } kind)
                continue;

            var declaration = WholeDeclaration(child);
            var name = declared.Locations.FirstOrDefault(l => l.SourceTree == child.SyntaxTree && declaration.Span.Contains(l.SourceSpan));
            symbols.Add(new EditorSymbol(
                declared is INamespaceSymbol ? NamespaceNameAsWritten(declaration) ?? declared.ToDisplayString() : declared.Name,
                kind,
                declared is INamespaceOrTypeSymbol ? null : declared.ToMinimalDisplayString(semanticModel, declaration.SpanStart, SignatureFormat),
                ToEditorRange(Location.Create(child.SyntaxTree, declaration.Span)),
                ToEditorRange(name ?? Location.Create(child.SyntaxTree, new TextSpan(declaration.SpanStart, 0))),
                declared is INamespaceOrTypeSymbol ? DeclaredSymbolsIn(declaration, semanticModel, declared, ct) : []));
        }

        return symbols;
    }

    /// <summary>
    /// Returns the kind an editor shows for <paramref name="symbol"/>, or <see langword="null"/> for
    /// a symbol that outlines and call hierarchies leave out (locals, parameters, accessors, lambdas).
    /// </summary>
    private static EditorSymbolKind? EditorKindOf(ISymbol symbol) => symbol switch
    {
        INamespaceSymbol => EditorSymbolKind.Namespace,
        INamedTypeSymbol type => type.TypeKind switch
        {
            TypeKind.Struct => EditorSymbolKind.Struct,
            TypeKind.Interface => EditorSymbolKind.Interface,
            TypeKind.Enum => EditorSymbolKind.Enum,
            TypeKind.Delegate => EditorSymbolKind.Delegate,
            TypeKind.Module => EditorSymbolKind.Module,
            _ => EditorSymbolKind.Class,
        },
        IMethodSymbol method => method.MethodKind switch
        {
            MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation or MethodKind.DeclareMethod
                or MethodKind.ReducedExtension or MethodKind.Destructor => EditorSymbolKind.Method,
            MethodKind.Constructor or MethodKind.StaticConstructor => EditorSymbolKind.Constructor,
            MethodKind.UserDefinedOperator or MethodKind.Conversion => EditorSymbolKind.Operator,
            _ => null,
        },
        IPropertySymbol => EditorSymbolKind.Property,
        IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => EditorSymbolKind.EnumMember,
        IFieldSymbol { IsConst: true } => EditorSymbolKind.Constant,
        IFieldSymbol => EditorSymbolKind.Field,
        IEventSymbol => EditorSymbolKind.Event,
        _ => null,
    };

    private static string? ContainerNameOf(ISymbol symbol) =>
        symbol.ContainingType?.ToDisplayString()
        ?? (symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null);

    /// <summary>
    /// Returns the whole Visual Basic block for its first statement (a <c>Class</c>, <c>Sub</c> or
    /// <c>Property</c> statement), which is what Visual Basic symbols give as their declaring syntax;
    /// any other node unchanged.
    /// </summary>
    private static SyntaxNode WholeDeclaration(SyntaxNode node) => node.Parent switch
    {
        VB.TypeBlockSyntax block when block.BlockStatement == node => block,
        VB.EnumBlockSyntax block when block.EnumStatement == node => block,
        VB.MethodBlockBaseSyntax block when block.BlockStatement == node => block,
        VB.PropertyBlockSyntax block when block.PropertyStatement == node => block,
        VB.EventBlockSyntax block when block.EventStatement == node => block,
        VB.NamespaceBlockSyntax block when block.NamespaceStatement == node => block,
        _ => node,
    };

    // "A.B" for "namespace A.B", without the root namespace that a Visual Basic project adds.
    private static string? NamespaceNameAsWritten(SyntaxNode declaration) => declaration switch
    {
        CS.BaseNamespaceDeclarationSyntax csharp => csharp.Name.ToString(),
        VB.NamespaceBlockSyntax vb => vb.NamespaceStatement.Name.ToString(),
        _ => null,
    };

    private static string HoverPrefix(ISymbol symbol) => symbol switch
    {
        ILocalSymbol => "(local) ",
        IParameterSymbol => "(parameter) ",
        IRangeVariableSymbol => "(range variable) ",
        ILabelSymbol => "(label) ",
        _ => string.Empty,
    };

    /// <summary>
    /// Returns the text of the <c>summary</c> element of a symbol's XML documentation, with
    /// <c>see</c> and <c>paramref</c> references as names and <c>c</c> elements as code, or
    /// <see langword="null"/> when it has none.
    /// </summary>
    private static string? DocumentationSummary(ISymbol symbol, CancellationToken ct)
    {
        var xml = symbol.GetDocumentationCommentXml(expandIncludes: true, cancellationToken: ct);
        if (string.IsNullOrWhiteSpace(xml))
            return null;

        XElement? summary;
        try
        {
            // A member's comment is one <member> element; a type's may be a bare fragment.
            summary = XElement.Parse($"<root>{xml}</root>").Descendants("summary").FirstOrDefault();
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }

        if (summary == null)
            return null;

        var text = new StringBuilder();
        foreach (var part in summary.Nodes())
        {
            text.Append(part switch
            {
                XText plain => plain.Value,
                XElement { Name.LocalName: "see" or "seealso" } see => see.Attribute("langword")?.Value is { } word
                    ? $"`{word}`"
                    : $"`{CrefName(see.Attribute("cref")?.Value ?? see.Attribute("href")?.Value ?? see.Value)}`",
                XElement { Name.LocalName: "paramref" or "typeparamref" } reference => $"`{reference.Attribute("name")?.Value}`",
                XElement { Name.LocalName: "c" } code => $"`{code.Value}`",
                XElement other => other.Value,
                _ => string.Empty,
            });
        }

        var normalized = string.Join(' ', text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length == 0 ? null : normalized;
    }

    // "M:Ns.Type.Method(System.Int32)" -> "Type.Method"; "T:Ns.Type" -> "Type".
    private static string CrefName(string cref)
    {
        var isMember = cref.Length > 2 && cref[1] == ':' && cref[0] != 'T';
        var name = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
        var parenthesis = name.IndexOf('(');
        if (parenthesis >= 0)
            name = name[..parenthesis];

        var parts = name.Split('.');
        return isMember && parts.Length >= 2 ? $"{parts[^2]}.{parts[^1]}" : parts[^1];
    }

    private static int NameMatchRank(string name, string query) =>
        string.Equals(name, query, StringComparison.OrdinalIgnoreCase) ? 0
        : name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1
        : 2;

    private static IReadOnlyList<EditorRange> SortRanges(IEnumerable<EditorRange> ranges) =>
        ranges
            .Distinct()
            .OrderBy(r => r.FilePath, StringComparer.Ordinal)
            .ThenBy(r => r.StartLine)
            .ThenBy(r => r.StartCharacter)
            .ToList();
}
