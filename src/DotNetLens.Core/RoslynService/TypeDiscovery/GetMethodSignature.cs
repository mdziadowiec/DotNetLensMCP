using Microsoft.CodeAnalysis;

namespace DotNetLensMcp;

public partial class RoslynService
{
    /// <summary>
    /// Gets detailed method signature including parameters, return type, and modifiers.
    /// </summary>
    public async Task<object> GetMethodSignatureAsync(
        string typeName,
        string methodName,
        int? overloadIndex = null)
    {
        EnsureSolutionLoaded();

        if (string.IsNullOrWhiteSpace(typeName))
        {
            return CreateErrorResponse(
                ErrorCodes.InvalidParameter,
                "typeName is required",
                hint: "Provide a type name like 'MyClass' or 'MyNamespace.MyService'"
            );
        }

        if (string.IsNullOrWhiteSpace(methodName))
        {
            return CreateErrorResponse(
                ErrorCodes.InvalidParameter,
                "methodName is required",
                hint: "Provide a method name like 'ProcessData' or 'Calculate'"
            );
        }

        var (type, typeError) = await ResolveTypeAsync(typeName);
        if (type == null)
            return typeError!;

        // The type's own methods with this name, then inherited ones that no method found so far overrides.
        var methods = new List<IMethodSymbol>();
        var overridden = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        for (var currentType = type; currentType != null; currentType = currentType.BaseType)
        {
            foreach (var candidate in currentType.GetMembers(methodName).OfType<IMethodSymbol>())
            {
                if (overridden.Contains(candidate.OriginalDefinition))
                    continue;

                methods.Add(candidate);
                for (var baseMethod = candidate.OverriddenMethod; baseMethod != null; baseMethod = baseMethod.OverriddenMethod)
                    overridden.Add(baseMethod.OriginalDefinition);
            }
        }

        var (method, methodError) = SelectOverload(methods, type, methodName, overloadIndex);
        if (method == null)
            return methodError!;

        var parameters = method.Parameters.Select(p => new
        {
            name = p.Name,
            type = p.Type.ToDisplayString(),
            isOptional = p.IsOptional,
            hasDefaultValue = p.HasExplicitDefaultValue,
            defaultValue = p.HasExplicitDefaultValue ? p.ExplicitDefaultValue?.ToString() : null,
            isParams = p.IsParams,
            refKind = p.RefKind.ToString(),
            isNullable = p.NullableAnnotation == NullableAnnotation.Annotated
        }).ToList();

        var typeParameters = method.TypeParameters.Select(tp => new
        {
            name = tp.Name,
            constraints = tp.ConstraintTypes.Select(c => c.ToDisplayString()).ToArray()
        }).ToList();

        return CreateSuccessResponse(
            data: new
            {
                name = method.Name,
                containingType = method.ContainingType.ToDisplayString(),
                fullSignature = method.ToDisplayString(),
                returnType = method.ReturnType.ToDisplayString(),
                isAsync = method.IsAsync,
                isStatic = method.IsStatic,
                isVirtual = method.IsVirtual,
                isOverride = method.IsOverride,
                isAbstract = method.IsAbstract,
                isExtensionMethod = method.IsExtensionMethod,
                accessibility = method.DeclaredAccessibility.ToString(),
                parameters,
                typeParameters,
                overloadCount = methods.Count,
                selectedOverload = methods.IndexOf(method),
                documentation = method.GetDocumentationCommentXml(),
                location = GetSymbolLocation(method)
            },
            suggestedNextTools: new[]
            {
                $"find_callers to see where {method.Name} is called",
                $"get_type_members for {type.Name} to see other methods",
                methods.Count > 1 ? $"get_method_signature with overloadIndex=0..{methods.Count - 1} to see other overloads" : null
            }.Where(s => s != null).ToArray()!
        );
    }
}
