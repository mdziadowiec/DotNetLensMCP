using DotNetLensMcp.Tests.Lsp;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// Tests on the MixedSample fixture for overload selection by the tools that take a method name,
/// and for check_type_compatibility with VB.NET types.
/// </summary>
/// <remarks>
/// <c>CsSample/TextJoiner.cs</c> declares <c>TextJoiner.Join</c> with two and three parameters, and
/// <c>CommaJoiner</c>, which overrides the two-parameter one. <c>VbNetSample/Measurement.vb</c> declares
/// a VB.NET structure.
/// </remarks>
[Collection("MixedSample")]
public class OverloadAndConversionTests : IAsyncLifetime
{
    private const string JoinOfTwo = "CsSample.TextJoiner.Join(string, string)";
    private const string JoinOfThree = "CsSample.TextJoiner.Join(string, string, string)";

    private RoslynService _service = null!;

    public async Task InitializeAsync()
    {
        _service = new RoslynService();
        var result = JObject.FromObject(await _service.LoadSolutionAsync(MixedSamplePaths.SolutionPath));
        result["success"]!.Value<bool>().Should().BeTrue($"MixedSample should load: {result["error"]}");
    }

    public Task DisposeAsync()
    {
        _service.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AnalyzeMethod_WithOverloadsAndNoIndex_ListsThem()
    {
        var result = await _service.AnalyzeMethodAsync("TextJoiner", "Join", includeCallers: false);

        var context = ErrorContext(result, ErrorCodes.AmbiguousMethod);
        context["overloads"]!.Select(o => o["signature"]!.Value<string>()).Should().Equal(JoinOfTwo, JoinOfThree);
        context["overloads"]!.Select(o => o["overloadIndex"]!.Value<int>()).Should().Equal(0, 1);
    }

    [Fact]
    public async Task AnalyzeMethod_WithOverloadIndex_AnalyzesThatOverload()
    {
        var data = Data(await _service.AnalyzeMethodAsync("TextJoiner", "Join", includeCallers: false, overloadIndex: 1));

        data["signature"]!["parameters"]!.Should().HaveCount(3);
        data["overloadIndex"]!.Value<int>().Should().Be(1);
        data["overloadCount"]!.Value<int>().Should().Be(2);
    }

    [Fact]
    public async Task AnalyzeMethod_WithOverloadIndexOutOfRange_ReportsInvalidParameter()
    {
        var result = await _service.AnalyzeMethodAsync("TextJoiner", "Join", includeCallers: false, overloadIndex: 2);

        ErrorContext(result, ErrorCodes.InvalidParameter)["overloads"]!.Should().HaveCount(2);
    }

    [Fact]
    public async Task AnalyzeMethod_WithOneOverload_NeedsNoIndex()
    {
        var data = Data(await _service.AnalyzeMethodAsync("CommaJoiner", "Join", includeCallers: false));

        data["signature"]!["fullSignature"]!.Value<string>().Should().Be("CsSample.CommaJoiner.Join(string, string)");
    }

    [Fact]
    public async Task GetCallGraph_WithOverloadIndex_StartsAtThatOverload()
    {
        var result = await _service.GetCallGraphAsync("TextJoiner", "Join", depth: 1, overloadIndex: 1);

        var graph = Data(result).ToString();
        graph.Should().Contain(JoinOfThree).And.Contain(JoinOfTwo, "the three-parameter overload calls the two-parameter one");
    }

    [Fact]
    public async Task GetCallGraph_WithOverloadsAndNoIndex_ListsThem()
    {
        var result = await _service.GetCallGraphAsync("TextJoiner", "Join");

        ErrorContext(result, ErrorCodes.AmbiguousMethod)["overloads"]!.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetMethodSource_WithOverloadIndex_ReturnsThatOverload()
    {
        var data = Data(await _service.GetMethodSourceAsync("TextJoiner", "Join", overloadIndex: 1));

        data["fullSource"]!.Value<string>().Should().Contain("third");
        data["overloadIndex"]!.Value<int>().Should().Be(1);
    }

    [Fact]
    public async Task GetMethodSignature_DoesNotCountAnOverriddenMethodAsAnOverload()
    {
        // CommaJoiner.Join(string, string) overrides TextJoiner's; the inherited three-parameter one is a real overload.
        var result = await _service.GetMethodSignatureAsync("CommaJoiner", "Join");

        ErrorContext(result, ErrorCodes.AmbiguousMethod)["overloads"]!.Select(o => o["signature"]!.Value<string>())
            .Should().Equal("CsSample.CommaJoiner.Join(string, string)", JoinOfThree);
    }

    [Fact]
    public async Task GetMethodSignature_WithOverloadIndex_SelectsTheOverride()
    {
        var data = Data(await _service.GetMethodSignatureAsync("CommaJoiner", "Join", overloadIndex: 0));

        data["containingType"]!.Value<string>().Should().Be("CsSample.CommaJoiner");
        data["isOverride"]!.Value<bool>().Should().BeTrue();
        data["overloadCount"]!.Value<int>().Should().Be(2);
    }

    [Fact]
    public async Task CheckTypeCompatibility_VbClassToItsInterface_IsImplicitReference()
    {
        var data = Data(await _service.CheckTypeCompatibilityAsync("TestService", "ITestInterface"));

        data["compatible"]!.Value<bool>().Should().BeTrue();
        data["conversionKind"]!.Value<string>().Should().Be("ImplicitReference");
        data["classifiedInProject"]!.Value<string>().Should().Be("VbNetSample");
    }

    [Fact]
    public async Task CheckTypeCompatibility_VbInterfaceToClass_RequiresCast()
    {
        var data = Data(await _service.CheckTypeCompatibilityAsync("ITestInterface", "TestService"));

        data["compatible"]!.Value<bool>().Should().BeTrue();
        data["requiresCast"]!.Value<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task CheckTypeCompatibility_VbStructureToObject_IsBoxing()
    {
        var data = Data(await _service.CheckTypeCompatibilityAsync("Measurement", "System.Object"));

        data["compatible"]!.Value<bool>().Should().BeTrue();
        data["isBoxing"]!.Value<bool>().Should().BeTrue();
        data["classifiedInProject"]!.Value<string>().Should().Be("VbNetSample");
    }

    [Fact]
    public async Task CheckTypeCompatibility_ObjectToVbStructure_IsUnboxing()
    {
        var data = Data(await _service.CheckTypeCompatibilityAsync("System.Object", "Measurement"));

        data["requiresCast"]!.Value<bool>().Should().BeTrue();
        data["isUnboxing"]!.Value<bool>().Should().BeTrue();
    }

    private static JToken Data(object response)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeTrue($"expected success but got: {json["error"]}");
        return json["data"]!;
    }

    private static JToken ErrorContext(object response, string expectedCode)
    {
        var json = JObject.FromObject(response);
        json["success"]!.Value<bool>().Should().BeFalse();
        var error = (JObject)json["error"]!;
        error.GetValue("code", StringComparison.OrdinalIgnoreCase)!.Value<string>().Should().Be(expectedCode);
        return error.GetValue("context", StringComparison.OrdinalIgnoreCase)!;
    }
}
