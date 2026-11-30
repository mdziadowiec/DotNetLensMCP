using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace DotNetLensMcp;

public partial class RoslynService
{
    public async Task<object> GetCallGraphAsync(
        string typeName,
        string methodName,
        int depth = 3,
        string direction = "callees",
        int? overloadIndex = null)
    {
        EnsureSolutionLoaded();

        if (depth is < 1 or > 10)
            return CreateErrorResponse(ErrorCodes.InvalidParameter, "depth must be between 1 and 10");

        if (direction is not ("callers" or "callees" or "both"))
            return CreateErrorResponse(ErrorCodes.InvalidParameter, "direction must be 'callers', 'callees', or 'both'");

        var (type, typeError) = await ResolveTypeAsync(typeName);
        if (type == null)
            return typeError!;

        var overloads = type.GetMembers(methodName).OfType<IMethodSymbol>().ToList();
        var (rootMethod, methodError) = SelectOverload(overloads, type, methodName, overloadIndex);
        if (rootMethod == null)
            return methodError!;

        var nodes = new Dictionary<string, object>(StringComparer.Ordinal);
        // A set: Roslyn finds a call once per project that compiles its file, such as each target
        // of a multi-target project.
        var edges = new HashSet<(string From, string To)>();
        // Methods already expanded. Reaching one again is not a cycle: in A -> B -> D, A -> C -> D,
        // D is reached twice.
        var visited = new HashSet<string>(StringComparer.Ordinal);

        var rootFqn = rootMethod.OriginalDefinition.ToDisplayString();
        nodes[rootFqn] = MakeCallGraphNode(rootMethod, isRoot: true);
        visited.Add(rootFqn);

        var queue = new Queue<(IMethodSymbol Symbol, string Fqn, int RemainingDepth)>();
        queue.Enqueue((rootMethod.OriginalDefinition, rootFqn, depth));

        using var cts = CreateTimeoutCts();
        while (queue.Count > 0)
        {
            var (current, currentFqn, remaining) = queue.Dequeue();
            if (remaining <= 0) continue;

            if (direction is "callees" or "both")
                await ExpandCalleesAsync(current, currentFqn, remaining, nodes, edges, visited, queue);

            if (direction is "callers" or "both")
                await ExpandCallersAsync(current, currentFqn, remaining, nodes, edges, visited, queue, cts.Token);
        }

        var edgeList = edges
            .OrderBy(e => e.From, StringComparer.Ordinal)
            .ThenBy(e => e.To, StringComparer.Ordinal)
            .ToList();
        var cycleNodes = NodesOnCycles(edgeList);

        return CreateSuccessResponse(
            data: new
            {
                root = rootFqn,
                direction,
                depth,
                nodeCount = nodes.Count,
                edgeCount = edgeList.Count,
                cycleCount = cycleNodes.Count,
                nodes = nodes.Values.ToList(),
                edges = edgeList.Select(e => new { from = e.From, to = e.To, kind = "calls" }).ToList(),
                cycleNodes
            },
            suggestedNextTools: new[]
            {
                "analyze_method for detailed analysis of a specific node",
                "find_callers for a targeted caller lookup without depth limit"
            }
        );
    }

    private async Task ExpandCalleesAsync(
        IMethodSymbol method,
        string methodFqn,
        int remaining,
        Dictionary<string, object> nodes,
        HashSet<(string From, string To)> edges,
        HashSet<string> visited,
        Queue<(IMethodSymbol, string, int)> queue)
    {
        var srcLocation = method.Locations.FirstOrDefault(l => l.IsInSource);
        if (srcLocation?.SourceTree == null) return;

        var doc = _solution!.GetDocument(srcLocation.SourceTree);
        if (doc == null) return;

        var root = await srcLocation.SourceTree.GetRootAsync();
        var semanticModel = await doc.GetSemanticModelAsync();
        if (semanticModel == null) return;

        var methodBody = SyntaxStrategy(doc).FindMethodBody(root, srcLocation.SourceSpan);
        if (methodBody == null) return;

        var localSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var invocation in SyntaxStrategy(doc).FindInvocations(methodBody))
        {
            var info = semanticModel.GetSymbolInfo(invocation);
            if (info.Symbol is not IMethodSymbol callee) continue;

            var callee0 = callee.OriginalDefinition;
            var calleeFqn = callee0.ToDisplayString();
            if (!localSeen.Add(calleeFqn)) continue;

            edges.Add((methodFqn, calleeFqn));
            if (!visited.Add(calleeFqn))
                continue;

            // A callee in a project of the other language is metadata here. Follow it into its declaration,
            // but keep the key this caller gave it, so the node's outgoing edges use the same key.
            var declaration = await ToSourceDefinitionAsync(callee0) as IMethodSymbol ?? callee0;
            nodes[calleeFqn] = MakeCallGraphNode(callee0, isRoot: false, declaration);

            if (remaining > 1 && declaration.Locations.Any(l => l.IsInSource))
                queue.Enqueue((declaration, calleeFqn, remaining - 1));
        }
    }

    private async Task ExpandCallersAsync(
        IMethodSymbol method,
        string methodFqn,
        int remaining,
        Dictionary<string, object> nodes,
        HashSet<(string From, string To)> edges,
        HashSet<string> visited,
        Queue<(IMethodSymbol, string, int)> queue,
        CancellationToken cancellationToken = default)
    {
        var callers = await SymbolFinder.FindCallersAsync(method, _solution!, cancellationToken: cancellationToken);

        foreach (var caller in callers)
        {
            if (caller.CallingSymbol is not IMethodSymbol callerMethod) continue;

            var caller0 = callerMethod.OriginalDefinition;
            var callerFqn = caller0.ToDisplayString();

            edges.Add((callerFqn, methodFqn));
            if (!visited.Add(callerFqn))
                continue;

            nodes[callerFqn] = MakeCallGraphNode(caller0, isRoot: false);

            if (remaining > 1 && caller0.Locations.Any(l => l.IsInSource))
                queue.Enqueue((caller0, callerFqn, remaining - 1));
        }
    }

    /// <summary>
    /// The methods that lie on a cycle of calls in the graph: those in a strongly connected
    /// component of more than one method, and those that call themselves. Sorted by name.
    /// </summary>
    private static List<string> NodesOnCycles(IReadOnlyList<(string From, string To)> edges)
    {
        var successors = edges
            .GroupBy(e => e.From, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.To).ToList(), StringComparer.Ordinal);
        var allNodes = edges.SelectMany(e => new[] { e.From, e.To }).Distinct(StringComparer.Ordinal).ToList();

        // Tarjan's algorithm, without recursion so a deep graph cannot overflow the stack.
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var result = new List<string>();
        var nextIndex = 0;

        foreach (var start in allNodes)
        {
            if (index.ContainsKey(start)) continue;

            var work = new Stack<(string Node, int NextSuccessor)>();
            work.Push((start, 0));
            index[start] = lowLink[start] = nextIndex++;
            stack.Push(start);
            onStack.Add(start);

            while (work.Count > 0)
            {
                var (node, next) = work.Pop();
                var nodeSuccessors = successors.GetValueOrDefault(node) ?? [];

                if (next < nodeSuccessors.Count)
                {
                    work.Push((node, next + 1));
                    var successor = nodeSuccessors[next];
                    if (!index.ContainsKey(successor))
                    {
                        index[successor] = lowLink[successor] = nextIndex++;
                        stack.Push(successor);
                        onStack.Add(successor);
                        work.Push((successor, 0));
                    }
                    else if (onStack.Contains(successor))
                    {
                        lowLink[node] = Math.Min(lowLink[node], index[successor]);
                    }
                    continue;
                }

                // All successors done: close the component if node is its root, then report to the parent.
                if (lowLink[node] == index[node])
                {
                    var component = new List<string>();
                    string member;
                    do
                    {
                        member = stack.Pop();
                        onStack.Remove(member);
                        component.Add(member);
                    }
                    while (member != node);

                    if (component.Count > 1 || successors.GetValueOrDefault(node)?.Contains(node) == true)
                        result.AddRange(component);
                }

                if (work.Count > 0)
                {
                    var parent = work.Peek().Node;
                    lowLink[parent] = Math.Min(lowLink[parent], lowLink[node]);
                }
            }
        }

        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private object MakeCallGraphNode(IMethodSymbol method, bool isRoot, IMethodSymbol? declaration = null)
    {
        var srcLoc = (declaration ?? method).Locations.FirstOrDefault(l => l.IsInSource);
        return new
        {
            id = method.ToDisplayString(),
            name = $"{method.ContainingType?.Name}.{method.Name}",
            containingType = method.ContainingType?.ToDisplayString(),
            kind = method.MethodKind.ToString(),
            isAsync = method.IsAsync,
            isExternal = srcLoc == null,
            isRoot,
            filePath = srcLoc != null ? FormatPath(srcLoc.GetLineSpan().Path) : null,
            line = srcLoc?.GetLineSpan().StartLinePosition.Line
        };
    }
}
