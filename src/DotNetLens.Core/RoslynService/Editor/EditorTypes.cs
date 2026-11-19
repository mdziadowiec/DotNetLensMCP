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
