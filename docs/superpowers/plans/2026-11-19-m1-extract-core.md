# M1: Extract DotNetLens.Core Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Split `src/DotNetLensMcp.csproj` into a Roslyn library `src/DotNetLens.Core` and the MCP executable `src/DotNetLens.Mcp`, with no change to runtime behavior, published output name, or NuGet package identity.

**Architecture:** Pure file moves (`git mv`) plus project files. Core holds `RoslynService` and every type it uses. Mcp holds the protocol loop, tool catalog and dispatch, and references Core directly (no daemon until M3). C# namespaces stay `DotNetLensMcp` in this milestone so no `.cs` file in `src/` changes content.

**Tech Stack:** .NET 10 SDK, Roslyn 5.0.0 (`Microsoft.CodeAnalysis.*`), `Microsoft.Build.Locator` 1.11.2, ICSharpCode.Decompiler, xUnit + FluentAssertions.

**Spec:** `docs/handoffs/lsp-front-end.md` (M1 row; "Target architecture" table; "Relevant locations").

## Global Constraints

- Mcp keeps `<AssemblyName>DotNetLensMcp</AssemblyName>`, `<PackageId>DotNetLensMcp</PackageId>`, `<ToolCommandName>dotnetlens</ToolCommandName>`, `<Version>1.0.4</Version>`. The live registration runs `dotnet <repo>\publish\DotNetLensMcp.dll` and must keep working.
- `MSBuildLocator.RegisterDefaults()` stays in Mcp's `Program.cs`, before any Roslyn type loads.
- Core: `<IsPackable>false</IsPackable>`, `<OutputType>Library</OutputType>`, `<InternalsVisibleTo Include="DotNetLensMcp.Tests" />`.
- No `.cs` file under `src/` changes content. Moves only (`git mv`, so history follows).
- The shared `Directory.Build.props` goes in `src/`, **not** the repo root. A root-level file would leak into `tests/**/TestSolutions/*`, which `MSBuildWorkspace` loads during tests.
- The version stays in one place: `src/DotNetLens.Mcp/DotNetLens.Mcp.csproj`.
- Don't bump the version or publish to NuGet.

## Decided file placement

| Goes to `src/DotNetLens.Core/` | Goes to `src/DotNetLens.Mcp/` |
|---|---|
| `RoslynService.cs`, `RoslynService/**` (all subfolders incl. `Language/`), `AdditionalTextFile.cs`, `ErrorCodes.cs`, `ResponseMetadata.cs`, `RoslynError.cs`, `SignatureChange.cs` | `Program.cs`, `McpServer.cs`, `McpToolCallHandler.cs`, `McpToolNames.cs`, `ToolCatalog.cs`, `ToolDescriptor.cs`, `ToolArguments.cs`, `JsonRpc.cs`, `JsonRpcRequest.cs`, `RequestId.cs` |

Checked: no Mcp file uses a Core `internal` type, so Core needs no `InternalsVisibleTo("DotNetLensMcp")`. `ErrorCodes` and `SignatureChange` are public and used by both sides, and they belong in Core.

## Review Focus

1. **Publish output drift.** `publish/` must hold the same files as before, plus `DotNetLens.Core.dll`/`.pdb` and nothing else. A missing `BuildHost-netcore/` or an extra `Microsoft.Build*.dll` breaks solution loading at runtime, and no unit test catches that. Task 3 diffs the file lists.
2. **Tool package contents.** `dotnet pack` must put `DotNetLens.Core.dll` under `tools/net10.0/any/`. Without it `dotnetlens` crashes on first call. Task 3 lists the nupkg.
3. **Self-hosted tests depend on project names.** The tests load `DotNetLensMcp.sln` itself and filter by project name `"DotNetLensMcp"`. Task 2 re-points every such assertion to the project that now holds the code, and doesn't delete them.
4. **The live server locks `publish/`.** Publishing over a running server fails partway and leaves a mixed folder. Task 4 publishes to a staging folder first, then swaps only after the user stops the server.
5. **The real stdio round trip.** Unit tests call `RoslynService` in process. Task 3 runs the staged dll through the M0 harness (`initialize` → `roslyn_load_solution` on MixedSample → `roslyn_get_diagnostics`) to prove the executable still works end to end.

---

### Task 1: Baselines and shared `src/Directory.Build.props`

**Files:**
- Create: `src/Directory.Build.props`
- Modify: `src/DotNetLensMcp.csproj` (remove the properties that moved into the props file)

- [ ] **Step 1: Record the baseline.** Run `dotnet build --configuration Release` and then `dotnet test --configuration Release --no-build`. Write down the passed/failed/skipped counts. If any test fails before the change, list it as pre-existing and don't fix it.
- [ ] **Step 2: Baseline the publish and pack output.** Run `dotnet publish src -c Release -o $env:TEMP\dotnetlens-m1\publish-before` and `dotnet pack src/DotNetLensMcp.csproj -c Release --no-build -o $env:TEMP\dotnetlens-m1\pack-before`. Save the relative file lists to `$env:TEMP\dotnetlens-m1\publish-before.txt` and `pack-before.txt` (sorted; use `unzip -l` or `[IO.Compression.ZipFile]` for the nupkg).
- [ ] **Step 3: Create `src/Directory.Build.props`** containing `TargetFramework=net10.0`, `ImplicitUsings=enable`, `Nullable=enable`, `LangVersion=14.0`, `RoslynVersion=5.0.0`, the Source Link/determinism block (`PublishRepositoryUrl`, `EmbedUntrackedSources`, `Deterministic`, `ContinuousIntegrationBuild` with its `GITHUB_ACTIONS` condition), `Authors`, `Copyright`, `RepositoryUrl`, and the `Microsoft.SourceLink.GitHub` 8.0.0 `PrivateAssets="All"` reference. Remove the same entries from `src/DotNetLensMcp.csproj`. Everything else, including `Version`, release notes and `PackAsTool`, stays in the csproj.
- [ ] **Step 4: Verify.** Build and test exactly as in Step 1. The counts must be identical.
- [ ] **Step 5: Commit** with `build: share common MSBuild properties via src/Directory.Build.props`.

### Task 2: Split into DotNetLens.Core and DotNetLens.Mcp

**Files:**
- Create: `src/DotNetLens.Core/DotNetLens.Core.csproj`
- Move: `src/DotNetLensMcp.csproj` → `src/DotNetLens.Mcp/DotNetLens.Mcp.csproj` (`git mv`), plus every file in the placement table
- Modify: `DotNetLensMcp.sln`, `tests/DotNetLensMcp.Tests/DotNetLensMcp.Tests.csproj`, `benchmarks/DotNetLensMcp.Benchmarks/DotNetLensMcp.Benchmarks.csproj`
- Modify (test data only): `tests/DotNetLensMcp.Tests/RoslynServiceTestBase.cs:33-34`, `InfrastructureTests.cs:66,156`, `DiscoveryToolTests.cs:41,66,86,137,147,152,158,182,193`, `benchmarks/DotNetLensMcp.Benchmarks/RoslynBenchmarks.cs:43`

**Interfaces:**
- Produces: `src/DotNetLens.Core/DotNetLens.Core.csproj` (assembly `DotNetLens.Core`, namespace `DotNetLensMcp`, public `RoslynService`). M2 (`DotNetLens.Lsp`) references it directly. `src/DotNetLens.Mcp/DotNetLens.Mcp.csproj` (assembly `DotNetLensMcp`).

- [ ] **Step 1: Move the files** with `git mv` according to the placement table. Keep the `RoslynService/` subfolder structure under `src/DotNetLens.Core/`.
- [ ] **Step 2: Write `DotNetLens.Core.csproj`.** It gets the five Roslyn/MSBuild package references from the old csproj (`Microsoft.Build.Framework` keeps `ExcludeAssets="runtime" PrivateAssets="all"`; Workspaces.MSBuild, CSharp.Workspaces, VisualBasic.Workspaces and Features use `$(RoslynVersion)`), `ICSharpCode.Decompiler`, the `<Content Remove=...BuildHost contentFiles>` item, `IsPackable=false`, and `InternalsVisibleTo DotNetLensMcp.Tests`.
- [ ] **Step 3: Trim `DotNetLens.Mcp.csproj`.** Add `<AssemblyName>DotNetLensMcp</AssemblyName>` and `<PackageId>DotNetLensMcp</PackageId>`, plus `<ProjectReference Include="..\DotNetLens.Core\DotNetLens.Core.csproj" />`. Keep `Microsoft.Build.Locator`, the `Content Remove` item, `CopyBuildHostAfterPublish`, `InternalsVisibleTo DotNetLensMcp.Tests`, and all package/tool metadata. Change the README pack path to `../../README.md`. Remove the Roslyn and Decompiler references, because they now come through Core.
- [ ] **Step 4: Update the solution.** Run `dotnet sln DotNetLensMcp.sln remove src/DotNetLensMcp.csproj`, then `dotnet sln DotNetLensMcp.sln add --solution-folder src src/DotNetLens.Core/DotNetLens.Core.csproj src/DotNetLens.Mcp/DotNetLens.Mcp.csproj`.
- [ ] **Step 5: Point the tests and benchmarks at the new projects.** The test csproj references both new projects, and the benchmarks csproj references `DotNetLens.Mcp`. Update the test data:
  - `RoslynServicePath` → `src/DotNetLens.Core/RoslynService.cs`, and `McpServerPath` → `src/DotNetLens.Mcp/McpServer.cs`. Same for `RoslynBenchmarks.cs:43`.
  - `SyncDocuments_WithSpecificFile_SyncsOnlyThatFile`: `"src/DotNetLens.Core/RoslynService.cs"`. Keep `totalSynced == 1`.
  - `GetProjectStructure_ReturnsSolutionInfo`: replace the `projects[0].name == "DotNetLensMcp"` check with "the project names include `DotNetLens.Core` and `DotNetLens.Mcp`, and each has `language == "C#"`". Project order is not part of the contract.
  - `FindAttributeUsages_WithProjectFilter_FiltersResults` → `projectName: "DotNetLens.Mcp"` (`JsonConverter` lives in `RequestId.cs`). Add `usages.Count > 0` so the filter is proven to match something.
  - `GetNuGetDependencies_ReturnsPackages` → find project `"DotNetLens.Mcp"`. It still has `Microsoft.Build.Locator`.
  - `GetNuGetDependencies_WithProjectFilter_FiltersResults` and `GetNuGetDependencies_IncludesVersion` → `"DotNetLens.Core"`. The first expects `projects[0].projectName == "DotNetLens.Core"`.
  - `GetDiRegistrations_ReturnsSuccessResponse`, `FindReflectionUsage_WithProjectFilter_FiltersResults`, `GetSourceGenerators_WithProjectFilter_FiltersResults`, `GetGeneratedCode_WithNonExistentFile_ReturnsError` → `"DotNetLens.Core"`.
- [ ] **Step 6: Run the build.** Run `dotnet build --configuration Release`. Expected: 0 errors, and no new warnings compared to the Task 1 baseline. If `Microsoft.Build.Locator` reports MSBuild assemblies in the Mcp output, fix the asset flags in Core and don't silence the check.
- [ ] **Step 7: Run the tests.** Run `dotnet test --configuration Release --no-build`. If you see _"The build host could not be found"_, first run `dotnet build tests/DotNetLensMcp.Tests/DotNetLensMcp.Tests.csproj -c Release --no-incremental`. Expected: the same counts as the Task 1 baseline.
- [ ] **Step 8: Confirm the move is clean.** Run `git diff --stat -M HEAD -- src` and check that every `.cs` move shows as a 100% rename.
- [ ] **Step 9: Commit** with `refactor: extract DotNetLens.Core library from the MCP executable`.

### Task 3: Prove publish, pack and stdio parity, then update docs

**Files:**
- Modify: `README.md` (line 70 publish command, the Project Structure table at lines ~313-324 and its paths, the architecture diagram if it names `src/` files)
- Modify: `CLAUDE.md` (Source layout table paths, Publishing section: csproj path `src/DotNetLens.Mcp/DotNetLens.Mcp.csproj` and the `dotnet pack src/DotNetLens.Mcp/DotNetLens.Mcp.csproj` command)

- [ ] **Step 1: Check the publish output against the baseline.** Run `dotnet publish src/DotNetLens.Mcp -c Release -o $env:TEMP\dotnetlens-m1\publish-after`, then save its file list and diff it against `publish-before.txt`. Expected: the only difference is the added `DotNetLens.Core.dll` and `DotNetLens.Core.pdb`.
- [ ] **Step 2: Check the pack output against the baseline.** Run `dotnet pack src/DotNetLens.Mcp/DotNetLens.Mcp.csproj -c Release --no-build -o $env:TEMP\dotnetlens-m1\pack-after`. Expected: `DotNetLensMcp.1.0.4.nupkg`, and the only difference from `pack-before.txt` is `tools/net10.0/any/DotNetLens.Core.dll` (plus `.pdb` if the baseline shipped `DotNetLensMcp.pdb`).
- [ ] **Step 3: Smoke-test over stdio.** Run the M0 memory-measure harness (a PowerShell script kept outside this repo) with `-Dll $env:TEMP\dotnetlens-m1\publish-after\DotNetLensMcp.dll -Solution <repo>\tests\DotNetLensMcp.Tests\TestSolutions\MixedSample\MixedSample.sln -WarmProject <...>\CsSample\CsSample.csproj`. Expected: `serverInfo.version == "1.0.4"`, `loadPayload.success == true`, `projectCount == 2`, no `error` key.
- [ ] **Step 4: Update the docs.** Update README.md and CLAUDE.md as listed above. The tool count (74) and the VB matrix don't change.
- [ ] **Step 5: Commit** with `docs: update paths for DotNetLens.Core / DotNetLens.Mcp split`.

### Task 4: Swap the live `publish/` (needs the user)

- [ ] **Step 1: Ask the user to stop every client** that runs `publish\DotNetLensMcp.dll` (Claude Code sessions with `dotnet-lens-mcp`). Check with `Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object CommandLine -like '*publish\DotNetLensMcp.dll*'`. Expected: no rows.
- [ ] **Step 2: Swap the folder.** Rename `publish` → `publish-pre-m1`, then copy `publish-after` → `publish`.
- [ ] **Step 3: Verify the live registration.** In a new Claude Code session, `claude mcp list` shows `dotnet-lens-mcp ✔ Connected`, and `roslyn_health_check` answers. Delete `publish-pre-m1` only after the user confirms.
