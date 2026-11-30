namespace DotNetLensMcp;

/// <summary>
/// A text range in a source file. Lines and characters are 0-based; characters count UTF-16 code units.
/// </summary>
/// <param name="FilePath">The absolute path of the file.</param>
public sealed record EditorRange(string FilePath, int StartLine, int StartCharacter, int EndLine, int EndCharacter);

/// <summary>
/// The severity of an <see cref="EditorDiagnostic"/>. Hidden diagnostics are never reported.
/// </summary>
public enum EditorDiagnosticLevel
{
    Error,
    Warning,
    Info,
}

/// <summary>
/// A compiler diagnostic for one document, independent of any editor protocol.
/// </summary>
/// <param name="Code">The diagnostic ID, for example <c>BC30451</c> or <c>CS0103</c>.</param>
public sealed record EditorDiagnostic(EditorRange Range, EditorDiagnosticLevel Level, string Code, string Message);

/// <summary>
/// The kind of an <see cref="EditorSymbol"/> or <see cref="EditorCallHierarchyItem"/>.
/// </summary>
public enum EditorSymbolKind
{
    Namespace,
    Class,
    Struct,
    Interface,
    Enum,
    EnumMember,
    Delegate,

    /// <summary>A Visual Basic <c>Module</c>.</summary>
    Module,
    Method,
    Constructor,
    Operator,
    Property,
    Field,
    Constant,
    Event,
}

/// <summary>
/// What an editor shows when the pointer rests on a symbol.
/// </summary>
/// <param name="Markdown">The symbol's declaration in a code block of its own language, followed by its documentation summary.</param>
/// <param name="Range">The range of the token the position is on.</param>
public sealed record EditorHover(string Markdown, EditorRange Range);

/// <summary>
/// A symbol declared in one document, with the symbols declared inside it.
/// </summary>
/// <param name="Detail">The signature of a member, or <see langword="null"/> for a type or namespace.</param>
/// <param name="Range">The whole declaration.</param>
/// <param name="SelectionRange">The name in the declaration; inside <paramref name="Range"/>.</param>
public sealed record EditorSymbol(
    string Name,
    EditorSymbolKind Kind,
    string? Detail,
    EditorRange Range,
    EditorRange SelectionRange,
    IReadOnlyList<EditorSymbol> Children);

/// <summary>
/// A symbol found by a search across the solution.
/// </summary>
/// <param name="ContainerName">The containing type or namespace, or <see langword="null"/> for the global namespace.</param>
/// <param name="Range">The name in the symbol's declaration.</param>
public sealed record EditorSymbolLocation(string Name, EditorSymbolKind Kind, string? ContainerName, EditorRange Range);

/// <summary>
/// A method, constructor, property or event in a call hierarchy.
/// </summary>
/// <param name="Detail">The containing type, or the namespace of a type.</param>
/// <param name="Range">The whole declaration.</param>
/// <param name="SelectionRange">
/// The name in the declaration. Asking for the incoming or outgoing calls at its start position
/// finds this item's symbol again.
/// </param>
public sealed record EditorCallHierarchyItem(
    string Name,
    EditorSymbolKind Kind,
    string? Detail,
    EditorRange Range,
    EditorRange SelectionRange);

/// <summary>
/// A member that calls the member a call hierarchy started from, or that it calls.
/// </summary>
/// <param name="Item">The calling member for incoming calls; the called member for outgoing calls.</param>
/// <param name="FromRanges">
/// The call sites: in <paramref name="Item"/> for incoming calls, in the member the hierarchy started
/// from for outgoing calls.
/// </param>
public sealed record EditorCall(EditorCallHierarchyItem Item, IReadOnlyList<EditorRange> FromRanges);
