# DotNetLensMcp

## Project Overview

**DotNetLensMcp** is an MCP server providing **74 AI-optimized tools** for .NET semantic code analysis, navigation, refactoring, and code generation using Microsoft Roslyn. It is a fork of [sharplens-mcp](https://github.com/pzalutski-pixel/sharplens-mcp) extended with VB.NET support and ILSpy-backed decompilation tools ported from [roslyn-codelens-mcp](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp). No upstream remote — this is a clean, detached fork; `origin` is this fork's own public GitHub repo.

**Language support:**

- Semantic/symbol-level tools (navigation, analysis, compound) — **C# and VB.NET**
- Syntax-level tools (refactoring, code generation, code actions) — **C# only**; `.vb` files return a structured `VB_NOT_SUPPORTED` error, never crash

**Tool categories (74 total):**

| Category               | Count | VB.NET                                                 |
| ---------------------- | ----- | ------------------------------------------------------ |
| Navigation & Discovery | 17    | ✅                                                      |
| Analysis               | 11    | ✅ (except `analyze_data_flow`, `analyze_control_flow`) |
| Refactoring            | 15    | `rename_symbol` only                                   |
| Code Generation        | 3     | ❌                                                      |
| Compound               | 6     | ✅                                                      |
| Discovery              | 2     | C# documents only (VB skipped silently)                |
| Infrastructure         | 8     | ✅                                                      |
| Quality Analysis       | 10    | 8 tools ✅; `find_naming_violations`, `find_god_objects` — C# only (VB projects skipped silently) |
| Decompilation          | 2     | ✅ (metadata-only; project language irrelevant)          |

**Source layout** (`src/`):

| File / Folder                        | Responsibility                                                      |
| ------------------------------------ | ------------------------------------------------------------------- |
| `Directory.Build.props`              | Shared MSBuild properties for every `src/` project (`<Version>`, TFM, LangVersion, `RoslynVersion`, Source Link) |
| `DotNetLens.Core/`                   | Library project: Roslyn workspace and all analysis code. No MCP types |
| `DotNetLens.Mcp/`                    | Exe project: MCP front-end. Assembly/package/tool name stay `DotNetLensMcp` / `dotnetlens` |
| `DotNetLens.Contracts/`              | Library project: front-end/daemon contract (`IDaemonService`, `IDaemonEvents`, DTOs, `ContractVersion`), `PipeNames`, `DaemonConnector` (connect-or-start), `DaemonLauncher` (detached spawn), `DaemonPaths`. No Roslyn reference |
| `DotNetLens.Daemon/`                 | Exe project: shared daemon, assembly `DotNetLensDaemon`. One Roslyn workspace per solution served over a named pipe; one FIFO `RequestQueue` (a canceled call that has not started is skipped; a disconnecting client cancels its calls); per-connection overlays (`OverlayTracker`); accept-failure backoff (`AcceptBackoff`); log at `%TEMP%/dotnet-lens-daemon/<pipe>.log`, moved to `.log.old` at start above 5 MB. Not packable on its own; ships inside the `DotNetLensMcp` package |
| `DotNetLens.Lsp/`                    | Exe project (experimental): LSP stdio front-end on the shared daemon; its code uses only Contracts (no Roslyn); assembly `DotNetLensLsp`; not packed or published, not counted in the 74 tools |
| `DotNetLens.Core/RoslynService.cs`   | Workspace core, language helpers, compilation cache, source-generator handling |
| `DotNetLens.Core/RoslynService/Language/`        | C#/VB strategy-pattern implementations; language-specific helpers   |
| `DotNetLens.Core/RoslynService/Navigation/`      | Symbol navigation — C#+VB                                           |
| `DotNetLens.Core/RoslynService/Analysis/`        | Diagnostics, structure, organize/format                             |
| `DotNetLens.Core/RoslynService/Refactoring/`     | Refactoring — C# only, guarded                                      |
| `DotNetLens.Core/RoslynService/CodeActions/`     | Code actions — C# only, guarded                                     |
| `DotNetLens.Core/RoslynService/CodeGeneration/`  | Code generation — C# only, guarded                                  |
| `DotNetLens.Core/RoslynService/Compound/`        | Data/control-flow — C# only, guarded                                |
| `DotNetLens.Core/RoslynService/TypeDiscovery/`   | Type/member queries — C#+VB                                         |
| `DotNetLens.Core/RoslynService/Discovery/`       | Attributes, DI, reflection, packages, source generators             |
| `DotNetLens.Core/RoslynService/QualityAnalysis/` | Quality analysis tools — large classes, god objects, naming, async/disposable violations, call graph, etc. |
| `DotNetLens.Core/RoslynService/Decompilation/`   | ILSpy-backed tools — peek IL, inspect external assembly; `PEFileCache`, `IlDisassemblerAdapter` helpers |
| `DotNetLens.Core/RoslynService/Editor/`         | Typed editor API that the daemon serves to the LSP front-end (DTO records in Contracts, no MCP or LSP types) |
| `DotNetLens.Core/Tools/McpToolCallHandler.cs`, `ToolArguments.cs` | Tool routing and argument mapping; shared by `InProcessToolHost` and the daemon |
| `DotNetLens.Contracts/FileUri.cs`, `SolutionLocator.cs` | URI ↔ path conversion; deterministic solution discovery (a folder: most projects wins) |
| `DotNetLens.Mcp/McpServer.cs`        | MCP protocol loop and JSON-RPC handling; a reader keeps reading stdin while one worker answers messages in order, so `notifications/cancelled` cancels a queued or running tool call |
| `DotNetLens.Mcp/ToolCatalog.cs`      | Tool definitions and input schemas                                  |
| `DotNetLens.Mcp/IToolHost.cs`, `InProcessToolHost.cs`, `DaemonToolHost.cs` | Where tool calls run: on the daemon (default; reconnects, retries a call once if the daemon was already gone) or in-process (`DOTNET_LENS_IN_PROCESS=1`). Load rule: a session's first `roslyn_load_solution`, and the first one after the `DOTNET_SOLUTION_PATH` auto-load (`ToolArguments.IsAutoLoad`), attach to the daemon's workspace; a repeat load of the same solution reloads it |
| `DotNetLens.Core/ErrorCodes.cs`      | Structured error code constants                                     |

---

## After Every Change — Keep Docs in Sync

After any code change, update both files before closing the session:

- **`README.md`** — user-facing: tool count, language support table, tool category tables, architecture diagram, `VbNetToolSupportMatrix`
- **`CLAUDE.md`** — agent-facing: Project Overview tool count and category table, Guarded Tools list

What typically needs updating:

| Change                    | README                                                    | CLAUDE.md                                   |
| ------------------------- | --------------------------------------------------------- | ------------------------------------------- |
| New tool added            | Tool count, category table, VB support matrix             | Project Overview tool count                 |
| Tool gains VB.NET support | Language support table, category table, VB support matrix | Guarded Tools list (remove it)              |
| Tool loses VB.NET support | Same                                                      | Guarded Tools list (add it)                 |
| New source file           | Architecture / Project Structure table                    | Project Overview source layout              |
| Version bump              | —                                                         | Publishing section (release notes guidance) |



---

## Architecture at a Glance

| Layer                | File(s)                                       | Responsibility                                                       |
| -------------------- | --------------------------------------------- | -------------------------------------------------------------------- |
| MCP tool dispatch    | `DotNetLens.Mcp/McpServer.cs`                 | Receives tool calls, hands them to an `IToolHost`, holds tool descriptions |
| Tool hosts           | `DotNetLens.Mcp/DaemonToolHost.cs`, `InProcessToolHost.cs` | Run tool calls on the shared daemon (default) or in-process; no-solution calls always in-process |
| Tool routing         | `DotNetLens.Core/Tools/McpToolCallHandler.cs` | Maps tool name and arguments to `RoslynService`; same code in-process and in the daemon |
| LSP front-end        | `DotNetLens.Lsp/LspHandlers.cs`               | LSP document sync, publishDiagnostics, definition, references, implementation, hover, document/workspace symbols, call hierarchy; one request queue; calls the daemon; resends open buffers on `documentsReset` |
| Front-end/daemon contract | `DotNetLens.Contracts/IDaemonService.cs`, `DaemonConnector.cs` | Typed pipe contract (generic tool call + editor calls); connect-or-start one daemon per pipe name |
| Shared daemon        | `DotNetLens.Daemon/LocalDaemonHost.cs`, `DaemonSession.cs` | Pipe server, one FIFO queue for all clients, call cancellation (`RoslynService.CallCancellation`), per-connection overlays, idle exit, `workspaceChanged` / `documentsReset` notifications |
| Roslyn service       | `DotNetLens.Core/RoslynService.cs`            | All Roslyn/Workspace logic; symbol queries, diagnostics, refactoring |
| Workspace management | `DotNetLens.Core/RoslynService.cs`            | Loads `.sln`/`.slnx`/`.csproj`; no file watcher: `sync_documents` reads changed files again. `_solution` is the server's view of the files; `_workspace.CurrentSolution` is only the load result. Tools that write files use `WriteSourceTextAsync` (keeps each file's encoding) and never `Workspace.TryApplyChanges`, which compares against the stale workspace copy |

---

## Guarded (VB.NET not supported) Tools

These tools call `GetCSharpOnlyToolErrorAsync` and return `VB_NOT_SUPPORTED` for `.vb` files.
Source of truth: grep for `GetCSharpOnlyToolErrorAsync` across `src/DotNetLens.Core/RoslynService/`.

```
extract_method            extract_variable          inline_variable
organize_usings           encapsulate_field         change_signature
extract_interface         add_null_checks           generate_equality_members
generate_constructor      implement_missing_members get_missing_members
get_code_actions_at_position                        apply_code_action_by_title
get_code_fixes            apply_code_fix
```

Quality analysis tools that skip VB.NET projects silently (return empty results, no error):

```
find_naming_violations    find_god_objects
```

These must return a descriptive error, not crash or return misleading output.

---

## Publishing a New Version

Version information lives in two files, one fact each:

- `src/Directory.Build.props` — `<Version>`, the single product version. It stamps every `src/` assembly, so `roslyn_health_check` (DotNetLens.Core) and MCP `initialize` (DotNetLensMcp) agree
- `src/DotNetLens.Mcp/DotNetLens.Mcp.csproj` — `<PackageReleaseNotes>`

The version is also part of the daemon pipe name (`dotnet-lens-{hash}-c{ContractVersion}-v{Version}`), so every version bump isolates new front-ends from daemons of the old build. Raise `PipeNames.ContractVersion` in `DotNetLens.Contracts` only when a change to `IDaemonService` / `IDaemonEvents` breaks older peers.

The pipe name does not include the build folder, so isolation is by version only. A daemon of the same version started from a dev `bin\` folder, for example by a dev LSP front-end, or by the dev LSP probe (`tools/lsp-probe/`) while it runs, also serves the `publish\` MCP server for the same solution, and it locks that `bin\` folder (a rebuild fails to overwrite its files) until its idle exit. Stop that daemon, or wait for its idle timeout, before you rebuild; check its command line to see which folder it runs from.

`origin` is the fork's public GitHub repo, but its workflows (`.github/workflows/`) run only on a GitHub release or a manual dispatch, and they still point to the old `src/DotNetLensMpc.csproj` path. Pushing does not publish anything. Publish manually.

### Steps

**1. Bump version and add release notes**

Increment `<Version>` in `src/Directory.Build.props`, then prepend a new entry to `<PackageReleaseNotes>` in `src/DotNetLens.Mcp/DotNetLens.Mcp.csproj`.

Version guidance: minor bump (x.Y.0) for new features, patch (x.y.Z) for fixes.

`RoslynVersion` in `src/Directory.Build.props` must be at least the compiler version that the newest .NET SDK's source generators reference, or Razor components and other generated code go missing. `roslyn_health_check` lists any analyzer assembly that needs a newer one under `analyzersNeedingNewerCompiler`. Raising it can also require a newer `Microsoft.Build.Framework` pin in `DotNetLens.Core.csproj` and the benchmark project.

**2. Build**

```powershell
dotnet build --configuration Release
```

**3. Run tests**

The test project requires `BuildHost-netcore` files in its output directory. They come
from its reference to `DotNetLens.Daemon`, whose copy-to-output items take them from the
`Microsoft.CodeAnalysis.Workspaces.MSBuild` package of `$(RoslynVersion)`. If tests fail with
_"The build host could not be found"_, or after a Roslyn version change, delete
`tests/DotNetLensMcp.Tests/bin/Release/net10.0/BuildHost-netcore` (the copy keeps files that
look newer) and rebuild the test project:

```powershell
dotnet build tests/DotNetLensMcp.Tests/DotNetLensMcp.Tests.csproj --configuration Release --no-incremental
```

Then run:

```powershell
dotnet test --configuration Release --no-build
```

All  tests should pass.

**4. Pack**

```powershell
dotnet pack src/DotNetLens.Mcp/DotNetLens.Mcp.csproj --configuration Release --no-build --output ./artifacts
```

Produces `artifacts/DotNetLensMcp.<version>.nupkg` and `.snupkg`. The package must contain, under `tools/net10.0/any/`, `DotNetLensDaemon.dll`, `.runtimeconfig.json` and `.deps.json` (the `PublishDaemonDepsFile` target adds the deps file) and `BuildHost-netcore/`. The same holds for a `dotnet publish` folder.

**Replacing a live `publish/` folder**

Running daemons lock the folder they started from, and they outlive the Claude Code sessions that started them (up to 10 idle minutes). Before you rename, delete or overwrite a `publish/` folder:

1. Close every Claude Code session that uses it.
2. Find the daemons: `dotnet.exe` processes whose command line contains `DotNetLensDaemon`. Stop only the ones whose command line points into that `publish/` folder.

```powershell
Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
    Where-Object CommandLine -like '*DotNetLensDaemon*' |
    Select-Object ProcessId, CommandLine
```

3. Swap the folder, then check in a new session that `roslyn_health_check` reports the new `serverVersion`.

**5. Push to NuGet.org (optional, ask user)**

```powershell
dotnet nuget push artifacts/DotNetLensMcp.<version>.nupkg `
    --api-key <NUGET_API_KEY> `
    --source https://api.nuget.org/v3/index.json
```

---
