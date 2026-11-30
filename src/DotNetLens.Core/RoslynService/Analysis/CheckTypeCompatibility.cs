using Microsoft.CodeAnalysis;

namespace DotNetLensMcp;

public partial class RoslynService
{
    /// <summary>
    /// Checks if one type can be assigned to another.
    /// </summary>
    public async Task<object> CheckTypeCompatibilityAsync(string sourceType, string targetType)
    {
        EnsureSolutionLoaded();

        var (source, sourceError) = await ResolveTypeAsync(sourceType, "Source type");
        if (source == null)
            return sourceError!;

        var (target, targetError) = await ResolveTypeAsync(targetType, "Target type");
        if (target == null)
            return targetError!;

        // Each type comes from the compilation of the project the lookup found it in. Types from
        // different compilations are unrelated symbols, so both are looked up again in one project.
        var common = await MapIntoOneCompilationAsync(source, target);
        if (common == null)
        {
            return CreateErrorResponse(
                ErrorCodes.AnalysisFailed,
                $"No project in the solution can use both {QualifiedName(source)} and {QualifiedName(target)}",
                hint: "A conversion exists only where both types are visible: in a project that declares or references both.",
                context: new { sourceType, targetType }
            );
        }

        var (compilation, sourceSymbol, targetSymbol) = common.Value;
        var conversion = ClassifyConversion(compilation, sourceSymbol, targetSymbol);

        string conversionKind;
        string reason;

        if (conversion.IsIdentity)
        {
            conversionKind = "Identity";
            reason = "Same type";
        }
        else if (conversion.IsImplicit)
        {
            if (conversion.IsReference)
            {
                conversionKind = "ImplicitReference";
                reason = $"{sourceType} inherits from or implements {targetType}";
            }
            else if (conversion.IsNumeric)
            {
                conversionKind = "ImplicitNumeric";
                reason = "Numeric widening conversion";
            }
            else if (conversion.IsBoxing)
            {
                conversionKind = "Boxing";
                reason = "Value type to object/interface";
            }
            else
            {
                conversionKind = "Implicit";
                reason = "Implicit conversion available";
            }
        }
        else if (conversion.IsExplicit)
        {
            if (conversion.IsUnboxing)
            {
                conversionKind = "Unboxing";
                reason = "Requires explicit cast (unboxing)";
            }
            else if (conversion.IsNumeric)
            {
                conversionKind = "ExplicitNumeric";
                reason = "Numeric narrowing - may lose precision";
            }
            else
            {
                conversionKind = "Explicit";
                reason = "Requires explicit cast";
            }
        }
        else
        {
            conversionKind = "None";
            reason = "No conversion exists between these types";
        }

        return CreateSuccessResponse(
            data: new
            {
                sourceType = source.ToDisplayString(),
                targetType = target.ToDisplayString(),
                classifiedInProject = compilation.AssemblyName,
                compatible = conversion.Exists,
                requiresCast = conversion.IsExplicit,
                conversionKind,
                reason,
                isReferenceConversion = conversion.IsReference,
                isNumericConversion = conversion.IsNumeric,
                isBoxing = conversion.IsBoxing,
                isUnboxing = conversion.IsUnboxing
            },
            suggestedNextTools: new[]
            {
                "get_base_types to see inheritance chain",
                "get_type_members to see available members"
            }
        );
    }

    /// <summary>The facts about a conversion that check_type_compatibility reports, in either language.</summary>
    private readonly record struct ConversionFacts(
        bool Exists, bool IsIdentity, bool IsImplicit, bool IsExplicit,
        bool IsReference, bool IsNumeric, bool IsBoxing, bool IsUnboxing);

    private static ConversionFacts ClassifyConversion(Compilation compilation, ITypeSymbol source, ITypeSymbol target)
    {
        if (compilation.Language == LanguageNames.CSharp)
        {
            var conversion = Microsoft.CodeAnalysis.CSharp.CSharpExtensions.ClassifyConversion(compilation, source, target);
            return new ConversionFacts(
                conversion.Exists, conversion.IsIdentity, conversion.IsImplicit, conversion.IsExplicit,
                conversion.IsReference, conversion.IsNumeric, conversion.IsBoxing, conversion.IsUnboxing);
        }

        // VB.NET: the language-neutral classification. Its "implicit" is VB's widening conversion.
        // It has no boxing flags, so they follow from the kinds of the two types.
        var common = compilation.ClassifyCommonConversion(source, target);
        var isExplicit = common.Exists && !common.IsImplicit;
        var builtIn = common.Exists && !common.IsUserDefined;
        return new ConversionFacts(
            common.Exists, common.IsIdentity, common.IsImplicit, isExplicit,
            common.IsReference, common.IsNumeric,
            IsBoxing: builtIn && common.IsImplicit && source.IsValueType && target.IsReferenceType,
            IsUnboxing: builtIn && isExplicit && source.IsReferenceType && target.IsValueType);
    }

    /// <summary>
    /// Finds a project in which both types are visible, and the two types as its compilation sees them.
    /// </summary>
    /// <remarks>
    /// The projects that declare the types are tried first, then the rest in solution order.
    /// </remarks>
    /// <returns>The compilation and both types, or <see langword="null"/> when no project sees both.</returns>
    private async Task<(Compilation Compilation, INamedTypeSymbol Source, INamedTypeSymbol Target)?> MapIntoOneCompilationAsync(
        INamedTypeSymbol source, INamedTypeSymbol target)
    {
        var declaringProjects = new[] { source, target }
            .Select(type => type.Locations.FirstOrDefault(loc => loc.IsInSource)?.SourceTree)
            .Select(tree => tree == null ? null : _solution!.GetDocument(tree)?.Project)
            .OfType<Project>();

        foreach (var project in declaringProjects.Concat(_solution!.Projects).Distinct())
        {
            var compilation = await GetProjectCompilationAsync(project);
            if (compilation == null)
                continue;

            var mappedSource = MapType(compilation, source);
            var mappedTarget = MapType(compilation, target);
            if (mappedSource != null && mappedTarget != null)
                return (compilation, mappedSource, mappedTarget);
        }

        return null;
    }

    /// <summary>
    /// Finds <paramref name="type"/> as <paramref name="compilation"/> sees it: the type with the
    /// same metadata name in the assembly with the same name.
    /// </summary>
    /// <returns>The type, or <see langword="null"/> when the compilation cannot see it.</returns>
    private static INamedTypeSymbol? MapType(Compilation compilation, INamedTypeSymbol type)
    {
        type = type.OriginalDefinition;

        if (type.SpecialType != SpecialType.None)
        {
            var special = compilation.GetSpecialType(type.SpecialType);
            return special.TypeKind == TypeKind.Error ? null : special;
        }

        var metadataName = FullMetadataName(type);
        var assemblyName = type.ContainingAssembly?.Name;

        if (compilation.Assembly.Name == assemblyName)
            return compilation.Assembly.GetTypeByMetadataName(metadataName);

        foreach (var reference in compilation.References)
        {
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly
                && assembly.Name == assemblyName)
            {
                var found = assembly.GetTypeByMetadataName(metadataName);
                if (found != null)
                    return found;
            }
        }

        // A framework type can live in another assembly when the project targets another framework,
        // for example mscorlib instead of System.Runtime. A source type must come from its own assembly.
        return type.Locations.Any(loc => loc.IsInSource) ? null : compilation.GetTypeByMetadataName(metadataName);
    }

    /// <summary>The name <see cref="Compilation.GetTypeByMetadataName"/> takes, such as <c>Ns.Outer+Inner`1</c>.</summary>
    private static string FullMetadataName(INamedTypeSymbol type)
    {
        if (type.ContainingType != null)
            return FullMetadataName(type.ContainingType) + "+" + type.MetadataName;

        var ns = type.ContainingNamespace;
        return ns == null || ns.IsGlobalNamespace ? type.MetadataName : ns.ToDisplayString() + "." + type.MetadataName;
    }
}
