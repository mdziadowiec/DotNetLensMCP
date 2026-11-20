using Microsoft.Build.Locator;
using DotNetLensMcp;

// Register MSBuild before any Roslyn code runs
try
{
    MSBuildLocator.RegisterDefaults();
}
catch (InvalidOperationException ex) when (ex.Message.Contains("No instances"))
{
    Console.Error.WriteLine("Error: No compatible MSBuild/SDK found.");
    Console.Error.WriteLine("DotNetLensMcp requires .NET 10.0 SDK or later.");
    Console.Error.WriteLine($"Details: {ex.Message}");
    return;
}

// Tool calls run on the solution's shared daemon, unless DOTNET_LENS_IN_PROCESS=1 keeps them in this process.
// Calls before any solution load run in this process either way.
using var server = Environment.GetEnvironmentVariable("DOTNET_LENS_IN_PROCESS") == "1"
    ? new McpServer()
    : new McpServer(new DaemonToolHost());
await server.RunAsync();
