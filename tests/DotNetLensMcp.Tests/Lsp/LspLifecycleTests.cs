using System.Diagnostics;
using System.Reflection;
using DotNetLensDaemon;
using DotNetLensLsp;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests.Lsp;

[Collection("MixedSample")]
public class LspLifecycleTests
{
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Dispose_DuringLoad_ReturnsPromptlyAndCompletesSolutionLoaded()
    {
        var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
        await using var daemon = new LocalDaemonHost(MixedSamplePaths.SolutionPath, pipeName, TimeSpan.FromMinutes(5));
        await daemon.StartAsync();
        var client = LspTestClient.Start(new LspServerOptions(PipeName: pipeName));
        await client.InitializeAsync(FileUri.FromLocalPath(Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!));
        client.Server.SolutionLoaded.IsCompleted.Should().BeFalse("the load takes seconds");

        var stopwatch = Stopwatch.StartNew();
        await client.DisposeAsync();
        stopwatch.Elapsed.Should().BeLessThan(Prompt, "exit must not wait for a solution load in progress");

        await client.Server.SolutionLoaded.WaitAsync(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Dispose_WithoutInitialized_ReturnsPromptly()
    {
        var client = LspTestClient.Start(new LspServerOptions(SolutionPath: MixedSamplePaths.SolutionPath));
        await client.RequestAsync("initialize", new { processId = (int?)null, rootUri = (string?)null, capabilities = new { } });

        var stopwatch = Stopwatch.StartNew();
        await client.DisposeAsync();

        stopwatch.Elapsed.Should().BeLessThan(Prompt, "a load that never started must not be waited for");
    }

    [Fact]
    public async Task Initialized_WithUnusableSolutionPath_CompletesSolutionLoaded()
    {
        await using var client = LspTestClient.Start(new LspServerOptions(SolutionPath: "bad\0path.sln"));

        await client.InitializeAsync("file:///d%3A/x");

        await client.Server.SolutionLoaded.WaitAsync(Prompt);
    }

    [Fact]
    public void LspAssembly_HasNoMemberNamesTheSelfHostingTestsLookUp()
    {
        // The suite loads DotNetLensMcp.sln itself and takes search_symbols hits for these names.
        string[] reserved =
        [
            "RoslynService", "McpServer", "LoadSolutionAsync", "CreateSuccessResponse",
            "GetHealthCheckAsync", "SemanticQueryAsync", "EnsureSolutionLoaded", "_workspace",
        ];
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
            | BindingFlags.Static | BindingFlags.DeclaredOnly;

        // The Contracts and Daemon assemblies are new in this milestone; the guard covers them too.
        var names = new[] { typeof(LspServer).Assembly, typeof(IDaemonService).Assembly, typeof(LocalDaemonHost).Assembly }
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetMembers(all).Select(m => m.Name).Append(t.Name));

        names.Where(n => reserved.Any(r => n.Contains(r, StringComparison.Ordinal)))
            .Should().BeEmpty();
    }

    [Fact]
    public void LspAssembly_DoesNotReferenceRoslyn()
    {
        typeof(LspServer).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => n.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                || n.StartsWith("DotNetLens.Core", StringComparison.Ordinal))
            .Should().BeEmpty("the LSP front-end reaches Roslyn only through the daemon");
    }

    [Fact]
    public async Task DaemonLost_ReconnectsAndResendsOpenDocuments()
    {
        var pipeName = $"dotnet-lens-test-{Guid.NewGuid():N}";
        var uri = FileUri.FromLocalPath(MixedSamplePaths.TestServiceVb);
        var brokenText = File.ReadAllText(MixedSamplePaths.TestServiceVb).Replace("Return _value", "Return _valu");
        var first = new LocalDaemonHost(MixedSamplePaths.SolutionPath, pipeName, TimeSpan.FromMinutes(5));
        LocalDaemonHost? second = null;
        try
        {
            await first.StartAsync();
            await using var client = LspTestClient.Start(new LspServerOptions(PipeName: pipeName));
            await client.InitializeAsync(FileUri.FromLocalPath(Path.GetDirectoryName(MixedSamplePaths.SolutionPath)!));
            await client.Server.SolutionLoaded.WaitAsync(TimeSpan.FromMinutes(2));
            await client.NotifyAsync("textDocument/didOpen", new
            {
                textDocument = new { uri, languageId = "vb", version = 1, text = brokenText },
            });
            ErrorCodes(await client.NextDiagnosticsAsync(uri, TimeSpan.FromSeconds(10))).Should().Contain("BC30451");

            // The replacement loads the file from disk, so only a resent buffer can bring the error back.
            await first.DisposeAsync();
            second = new LocalDaemonHost(MixedSamplePaths.SolutionPath, pipeName, TimeSpan.FromMinutes(5));
            await second.StartAsync();

            ErrorCodes(await client.NextDiagnosticsAsync(uri, TimeSpan.FromMinutes(2))).Should().Contain("BC30451");
        }
        finally
        {
            await first.DisposeAsync();
            if (second is not null)
                await second.DisposeAsync();
        }
    }

    private static IEnumerable<string?> ErrorCodes(System.Text.Json.JsonElement published) =>
        published.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()).ToList();
}
