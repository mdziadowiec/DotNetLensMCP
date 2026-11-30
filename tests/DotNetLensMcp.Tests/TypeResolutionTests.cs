using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Tests for how tools that take a type name find the type, through get_type_overview.
/// </summary>
/// <remarks>
/// This solution has fitting cases: <c>RequestQueue</c> is declared in both DotNetLens.Daemon and
/// DotNetLens.Lsp, and the test project, which loads before both, has <c>LocalDaemonHostTests</c>
/// and <c>RequestQueueCancellationTests</c>.
/// </remarks>
public class TypeResolutionTests : RoslynServiceTestBase
{
    [Fact]
    public async Task ExactName_InLaterProject_BeatsPartialNameInEarlierProject()
    {
        var result = await Service.GetTypeOverviewAsync("LocalDaemonHost");

        var data = GetData(result);
        data["typeName"]!.Value<string>().Should().Be("DotNetLensDaemon.LocalDaemonHost");
    }

    [Fact]
    public async Task SameNameInTwoProjects_ReportsBothCandidates()
    {
        var result = await Service.GetTypeOverviewAsync("RequestQueue");

        AssertError(result, ErrorCodes.AmbiguousType);
        var context = ErrorContext(result);
        context["partialMatch"]!.Value<bool>().Should().BeFalse();
        context["candidates"]!.Select(c => c["fullyQualifiedName"]!.Value<string>())
            .Should().Equal("DotNetLensDaemon.RequestQueue", "DotNetLensLsp.RequestQueue");
    }

    [Theory]
    [InlineData("DotNetLensLsp.RequestQueue")]
    [InlineData("dotnetlenslsp.requestqueue")]
    public async Task QualifiedName_PicksOneOfTheSameNamedTypes(string typeName)
    {
        var result = await Service.GetTypeOverviewAsync(typeName);

        var data = GetData(result);
        data["typeName"]!.Value<string>().Should().Be("DotNetLensLsp.RequestQueue");
    }

    [Fact]
    public async Task UniquePartialName_FindsTheType()
    {
        var result = await Service.GetTypeOverviewAsync("LocalDaemonHostTest");

        var data = GetData(result);
        data["typeName"]!.Value<string>().Should().Be("DotNetLensMcp.Tests.Daemon.LocalDaemonHostTests");
    }

    [Fact]
    public async Task PartialNameOfSeveralTypes_ReportsThem()
    {
        var result = await Service.GetTypeOverviewAsync("RequestQueu");

        AssertError(result, ErrorCodes.AmbiguousType);
        var context = ErrorContext(result);
        context["partialMatch"]!.Value<bool>().Should().BeTrue();
        context["candidates"]!.Select(c => c["fullyQualifiedName"]!.Value<string>())
            .Should().Contain(new[] { "DotNetLensDaemon.RequestQueue", "DotNetLensLsp.RequestQueue" });
    }

    [Fact]
    public async Task UnknownName_ReportsTypeNotFound()
    {
        var result = await Service.GetTypeOverviewAsync("NoSuchTypeAnywhere42");

        AssertError(result, ErrorCodes.TypeNotFound);
    }

    private static JToken ErrorContext(object response)
    {
        var error = (JObject)JObject.FromObject(response)["error"]!;
        return error.GetValue("context", StringComparison.OrdinalIgnoreCase)!;
    }
}
