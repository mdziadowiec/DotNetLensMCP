# DotNetLensMcp

[![License](https://img.shields.io/badge/License-Apache%202.0-blue.svg)](LICENSE)

A Model Context Protocol (MCP) server providing **74 AI-optimized tools** for .NET semantic code analysis, navigation, refactoring, and code generation using Microsoft Roslyn.

**DotNetLensMcp** is a fork of [sharplens-mcp](https://github.com/pzalutski-pixel/sharplens-mcp) extended with **VB.NET support** and ILSpy-backed decompilation tools ported from [roslyn-codelens-mcp](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp). Semantic and symbol-level tools work across both C# and VB.NET. Syntax-level refactoring and code generation remain C#-only with graceful "not supported" responses for `.vb` files.

Built for AI coding agents — provides compiler-accurate code understanding that AI cannot infer from reading source files alone.

[cs]: https://img.shields.io/badge/C%23-239120?style=flat-square&logo=csharp&logoColor=white
[vb]: https://img.shields.io/badge/VB.NET-512BD4?style=flat-square&logo=dotnet&logoColor=white

## Features

- **74 tools** — Navigation, analysis, refactoring, code generation, quality analysis, decompilation, and diagnostics
- **C# and VB.NET support** — Navigation, analysis, quality analysis, and decompilation work across both languages; code generation and most refactoring are C# only
- **Compiler-accurate analysis** — Powered by Roslyn; resolves semantic references, not text matches
- **ILSpy decompilation** — Browse IL bytecode and external assembly APIs without access to source
- **Preview mode** — Inspect refactoring changes before applying them
- **Batch operations** — Multiple lookups in one call to reduce context usage
- **Shared daemon** — One Roslyn workspace per solution, shared by every Claude Code session and the experimental LSP front-end; see [Shared Daemon](#shared-daemon)
- **Structured responses** — Consistent `success/error/data` format with `suggestedNextTools` to chain tools efficiently

## Why Use This with Claude Code?

Claude Code's built-in LSP covers basic navigation. DotNetLensMcp adds compiler-accurate analysis that LSP and text search cannot provide:

| Capability | Native LSP | DotNetLensMcp |
|------------|:----------:|:-------------:|
| Impact analysis — what callers/types break if this changes? | ❌ | ✅ |
| Dead code detection | ❌ | ✅ |
| Data flow & control flow analysis | ❌ | ✅ |
| Complexity metrics (cyclomatic, cognitive, nesting depth) | ❌ | ✅ |
| Circular dependency detection | ❌ | ✅ |
| Call graph traversal | ❌ | ✅ |
| Async violations (async void, .Result/.Wait() blocking) | ❌ | ✅ |
| IDisposable misuse detection | ❌ | ✅ |
| Naming violations, god objects & large class detection | ❌ | ✅ |
| Safe refactoring with preview before apply | ❌ | ✅ |
| Code generation (constructors, equality members, null checks) | ❌ | ✅ |
| IL decompilation & external assembly inspection | ❌ | ✅ |
| Source generator introspection | ❌ | ✅ |
| DI registration scanning | ❌ | ✅ |
| Batch lookups in one call | ❌ | ✅ |

## Language Support

| Capability | ![C#][cs] | ![VB.NET][vb] |
|------------|:---------:|:-------------:|
| Navigation & discovery | ✅ | ✅ |
| Analysis | ✅ | ✅ (9/11 tools) |
| Refactoring | ✅ | ✅ (2/15 tools) |
| Code generation | ✅ | ❌ |
| Quality analysis | ✅ | ✅ (8/10 tools) |
| Decompilation | ✅ | ✅ |

Unsupported tools return a structured `VB_NOT_SUPPORTED` error — they never crash or return misleading output.

## Requirements

- **.NET 10.0 SDK or later** — required to build and run the MCP server
- Analyzes .NET solutions containing C# projects, VB.NET projects, or both, including projects targeting earlier supported .NET TFMs
- MCP-compatible AI agent

## Installation

```bash
git clone https://github.com/mdziadowiec/DotNetLensMCP
cd DotNetLensMCP
dotnet publish src/DotNetLens.Mcp -c Release -o ./publish
```

Run with:
```bash
dotnet publish/DotNetLensMcp.dll
```

The publish folder also holds `DotNetLensDaemon.dll`, the [shared daemon](#shared-daemon) that the MCP server starts when it loads a solution.

> For the upstream NuGet/npm packages (`dotnet tool install -g SharpLensMcp` / `npx -y sharplens-mcp`), see the [original sharplens-mcp repository](https://github.com/pzalutski-pixel/sharplens-mcp). Those packages do not include VB.NET support.

## Configuration

| Environment Variable | Description | Default |
|---------------------|-------------|---------|
| `DOTNET_SOLUTION_PATH` | Path to a `.sln` or `.slnx` file, or to a folder that holds one, to auto-load on startup. In a folder, the solution with the most projects wins. The server answers `initialize` at once; tool calls wait until the auto-load has finished | None (must call `load_solution`) |
| `DOTNETLENS_ABSOLUTE_PATHS` | Use absolute paths instead of relative | `false` (relative paths save tokens) |
| `ROSLYN_LOG_LEVEL` | Logging verbosity: `Trace`, `Debug`, `Information`, `Warning`, `Error` | `Information` |
| `ROSLYN_TIMEOUT_SECONDS` | Timeout for long-running Roslyn operations (compilation, reference search); returns a structured `TIMEOUT` error when exceeded | `30` |
| `ROSLYN_MAX_DIAGNOSTICS` | Maximum diagnostics to return | `100` |
| `ROSLYN_ENABLE_SEMANTIC_CACHE` | Enable semantic model caching | `true` (set to `false` to disable) |
| `DOTNET_LENS_IN_PROCESS` | Set to `1` to run every tool in the MCP server process instead of on the [shared daemon](#shared-daemon) | Not set (daemon mode) |
| `DOTNET_LENS_DAEMON_IDLE_MINUTES` | Minutes the daemon stays alive with no connected clients | `10` |
| `DOTNET_LENS_DAEMON_PATH` | The `DotNetLensDaemon.dll` to start, or the folder that holds it | The folder of the front-end |

If `DOTNET_SOLUTION_PATH` is not set, you must call the `load_solution` tool before using other tools.

In daemon mode, the daemon reads `DOTNETLENS_ABSOLUTE_PATHS`, `ROSLYN_TIMEOUT_SECONDS`, `ROSLYN_MAX_DIAGNOSTICS` and `ROSLYN_ENABLE_SEMANTIC_CACHE` from the environment of the front-end that started it. See [Shared Daemon](#shared-daemon).

### Source generators from the .NET SDK

The .NET SDK ships source generators, such as the one that turns `.razor` files into component classes, built against its own C# compiler. Roslyn does not load a generator built against a newer compiler than its own, so the code it would generate is missing: types are not found, and code that uses them shows false errors. DotNetLens uses Roslyn 5.12, which runs the generators of SDK 11.0.100 and older.

When a solution's SDK is newer, the `roslyn_load_solution` result and `roslyn_health_check` list the affected assemblies under `analyzersNeedingNewerCompiler`, with the compiler version each needs and the projects that use it. Update DotNetLens to a build with a newer Roslyn. The SDK a solution uses follows its `global.json`; without one, it is the newest installed SDK.

## Shared Daemon

From version 1.1.0, the Roslyn workspace runs in a separate process, `DotNetLensDaemon`, not in the MCP server. There is one daemon per solution and server version. Every front-end that works on that solution connects to it over a named pipe: the MCP server of each Claude Code session, and the experimental LSP front-end. The daemon loads the solution when it starts. A front-end that connects to a daemon that is already running uses the loaded workspace and does not load it again, so all front-ends see the same workspace.

### Lifetime

- A front-end connects to the daemon of its solution, and starts it if none is running:
  - on `roslyn_load_solution`;
  - on the auto-load from `DOTNET_SOLUTION_PATH`, which runs when the MCP server starts;
  - on the LSP front-end's `initialized` notification.
- Without `DOTNET_SOLUTION_PATH`, nothing starts a daemon at session start. Tool calls made before a solution is loaded, such as `health_check`, run in the MCP server and do not start a daemon.
- Front-ends share a daemon only when they name the same solution file. The MCP server uses the solution you load, or the one that `DOTNET_SOLUTION_PATH` names. The LSP front-end uses the solution it is given or `DOTNET_SOLUTION_PATH`. Without either, it searches the editor's workspace folder and then its parent folders, and in a folder with several `.sln` or `.slnx` files it picks the one with the most projects. If a folder holds several solutions, make sure that MCP loads the same one.
- When a session loads another solution, it connects to the daemon of that solution. The daemon of the first solution keeps its workspace in memory until its idle timeout.
- The daemon is detached, so it outlives the session that started it. It exits after 10 minutes with no connected clients. Set another timeout with `DOTNET_LENS_DAEMON_IDLE_MINUTES`, or with the daemon's `--idle-minutes` argument.
- The pipe name is `dotnet-lens-{hash}-c{contract}-v{version}`. The hash comes from the full solution path. Because the name contains the server version, a front-end never talks to a daemon from another build. An old daemon exits after its idle timeout.
- `DOTNET_LENS_IN_PROCESS=1` turns the daemon off for the MCP server. Every tool then runs in the MCP server process, as before 1.1.0. The LSP front-end always uses the daemon.
- The LSP front-end writes a message log only when you ask for one, with `--log <file>` or `DOTNET_LENS_LSP_LOG=<file>`. The log records every message in both directions, including the full text of open documents. Errors always go to stderr.
- `DOTNET_LENS_DAEMON_PATH` names the `DotNetLensDaemon.dll` to start, or its folder. By default, a front-end starts the daemon from its own folder.

### Environment

The daemon inherits the environment of the front-end that started it. Front-ends that connect later do not change it. Give every front-end of a solution the same `ROSLYN_TIMEOUT_SECONDS`, `ROSLYN_MAX_DIAGNOSTICS`, `ROSLYN_ENABLE_SEMANTIC_CACHE` and `DOTNETLENS_ABSOLUTE_PATHS`. For example, if two sessions set different values of `ROSLYN_TIMEOUT_SECONDS`, the daemon enforces the value of the session that started it, and the `TIMEOUT` error in the other session names its own value.

### One queue for every client

The daemon runs the calls of all its clients one at a time, in arrival order, so a call waits for the calls ahead of it. A slow call, such as `roslyn_find_unused_code` on a large solution, also delays the calls of other sessions.

- When a client disconnects, for example because its session closed, the daemon skips that client's calls that have not started. Its running call stops at its next cancellation check. Reference searches and the other operations that `ROSLYN_TIMEOUT_SECONDS` bounds make that check; other tools run to the end.
- The LSP front-end passes the editor's `$/cancelRequest` for its requests that read the workspace (definition, references, implementation, hover, document and workspace symbols, and call hierarchy) on to the daemon.
- During a solution load, those requests wait for the load for up to 30 seconds, also when they arrive right after `initialized`. If it is still running, they fail with `RequestFailed` and the message that the solution is still loading, so an empty result always means that nothing was found.
- The MCP server acts on `notifications/cancelled`, which Claude Code sends, for example, when a tool call outlasts `MCP_TOOL_TIMEOUT`. It keeps reading messages while a call runs, and still runs the calls one at a time in arrival order. A canceled call that has not started is skipped, a running one stops at its next cancellation check, and neither gets a response. On the daemon, the call is canceled there as well.

### Log

The daemon never writes to stdout. It logs its start, solution loads, client connects and disconnects, the idle exit and errors to `%TEMP%/dotnet-lens-daemon/<pipe>.log`, where `<pipe>` is the pipe name. When a daemon starts and the log is larger than 5 MB, the daemon renames it to `<pipe>.log.old`, which replaces any earlier one, and starts a new log.

### When the daemon stops

- If the daemon exited or was killed before a tool call, the call starts a new daemon, waits until the daemon loads the same solution, and then runs. The call is retried once.
- A call that was running when the daemon stopped is not run again, because it may already have changed files. It returns an error that says the connection was lost during the call and that its outcome is unknown. The next call reconnects.
- The new daemon reads every file from disk. The LSP front-end sends the unsaved text of its open documents to the new daemon again. `roslyn_sync_documents` takes file paths and reads the files from disk, so the new daemon's load already includes what it read: you do not have to run it again.

### Behaviour changes in 1.1.0

- **Load path.** In daemon mode, `roslyn_load_solution` resolves a relative path, or a folder, to the full path of the solution. For a folder, it picks the solution with the most projects. The response shows the full path.
- **Auto-load from a folder.** When `DOTNET_SOLUTION_PATH` is a folder, the auto-load picks the `.sln` or `.slnx` with the most projects. Ties go to the first path in ordinal order. Before 1.1.0, it took the first `.sln` file. This applies in both modes.
- **First load attaches.** A session's first `roslyn_load_solution`, and the auto-load, connect to the daemon of the solution. A `roslyn_load_solution` call right after the auto-load from `DOTNET_SOLUTION_PATH`, for the same solution, also attaches: the auto-load is not a load that you asked for, so it is not the first of a repeat. It returns the daemon's load result and does not reload. If that daemon is already running, because another session or the LSP front-end started it, or because a session ended less than the idle timeout ago, the session uses its loaded workspace and does not load the solution again. The response is the result of the daemon's own load. If that load failed, the session loads the solution again.
- **Stale workspace after attach.** A daemon that was already running keeps the workspace it has. It does not see files that were changed on disk outside an editor while it ran, for example by `git checkout`. Run `roslyn_sync_documents`, or call `roslyn_load_solution` again in the same session, which reloads the solution. After the auto-load, the first call attaches, so the second one reloads.
- **Reload.** A repeat `roslyn_load_solution` for the same solution in the same session reloads it from disk, for every front-end of the daemon. The auto-load from `DOTNET_SOLUTION_PATH` does not count as a load, so the first `roslyn_load_solution` after it attaches and only the next one reloads. The reload drops the unsaved editor text that LSP clients sent, and the LSP front-end then sends its open buffers again. Until it does, MCP tools can see the disk text of a file that has unsaved changes in the editor.
- **Relative file paths.** A relative `filePath` or `contextFilePath` is resolved against the working directory of the MCP server, as before 1.1.0, although the daemon runs in another folder. When no file is there, it is resolved against the solution folder, which the relative paths in tool results start from, so a path from a result works as an argument even when the MCP server runs in another folder.
- **Write tools that do not update the workspace.** `format_document_batch`, `organize_usings_batch`, `add_null_checks` and `generate_equality_members` with `preview: false` write the files to disk but do not change the workspace, as before 1.1.0. Other tools, and the LSP front-end, see the old text until you run `roslyn_sync_documents`, and the LSP front-end does not publish new diagnostics for those files.
- **Closed editor sessions.** When an LSP session ends, the daemon reads each file whose unsaved text that session sent from disk again.

### Behaviour changes in 1.2.1

- **Rename writes its own files.** `rename_symbol` with `preview: false` writes each changed file once, in that file's encoding: a byte order mark stays, a file without one gets none, and a Windows-1252 file stays Windows-1252. It no longer goes through `Workspace.TryApplyChanges`, which refused every rename after the first one in a daemon's lifetime and, after a `sync_documents` call, wrote files that the rename did not change.
- **Rename refuses out-of-date files.** If a file that the rename would change differs on disk from the server's text, the rename writes nothing and returns `INVALID_OPERATION` with the files to pass to `sync_documents`. This also covers a file whose unsaved editor text the LSP front-end sent.
- **Sync reports real changes.** `sync_documents` updates a document only when its text or encoding differs from the file, so a sync without arguments of an unchanged solution reports 0 updated files and keeps the cached compilations. It reads files with the same encoding detection as the load: before, it read every file as UTF-8. The reply lists at most 50 paths per kind (`filesListTruncated`); the counts stay exact.
- **Other write tools keep the encoding.** `apply_code_fix`, `apply_code_action_by_title`, `add_null_checks`, `generate_equality_members`, `format_document_batch` and `organize_usings_batch` write each file in its own encoding. Before, they wrote UTF-8 without a byte order mark.
- **Server instructions.** The MCP `initialize` reply includes `instructions` on when to use the tools, which Claude Code adds to the model's system prompt, so the [CLAUDE.md tip](#claudemd-tip) is optional.
- **Unbuilt solutions.** The load result and `roslyn_health_check` report `projectsWithoutBuildOutput`. When it is above 0, `find_implementations`, `find_references`, `find_callers` and `get_derived_types` add a `warning` to a result that found nothing. Code that the build generates, such as the classes of XAML files, is missing in an unbuilt solution, so such a result may be incomplete.

### Stopping daemons

A running daemon locks the files in the folder it started from. Stop it before you replace or delete that folder, for example a `publish/` folder. Daemons are `dotnet.exe` processes whose command line contains `DotNetLensDaemon`:

```powershell
Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
    Where-Object CommandLine -like '*DotNetLensDaemon*' |
    Select-Object ProcessId, CommandLine
```

The command line also shows the solution (`--solution`) and the pipe (`--pipe`) of each daemon.

## Claude Code Setup

1. **Build and publish** (see [Installation](#installation))

2. **Create `.mcp.json` in your project root**:
```json
{
  "mcpServers": {
    "dotnetlens": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["/absolute/path/to/publish/DotNetLensMcp.dll"],
      "env": {
        "DOTNET_SOLUTION_PATH": "/path/to/your/Solution.sln"
      }
    }
  }
}
```

3. **Restart Claude Code** to load the MCP server

4. **Verify** by asking Claude to run a health check on the Roslyn server

### CLAUDE.md tip

The server's `initialize` reply already tells Claude when to use the tools. For stronger steering, add this to your project's `CLAUDE.md`:

```
For .NET code analysis (C# and VB.NET), prefer DotNetLensMcp tools over native tools:

Navigation & lookup:
- Use `roslyn_search_symbols` instead of Grep for finding types, methods, and members by name
- Use `roslyn_go_to_definition` to jump to any symbol's declaration
- Use `roslyn_get_method_source` instead of Read for viewing a method body without opening the full file
- Use `roslyn_get_type_members` to inspect all members of a type before reading its source

Impact analysis:
- Use `roslyn_find_references` for semantic (not text) references — won't miss renamed symbols
- Use `roslyn_find_callers` before changing a method signature to see all call sites
- Use `roslyn_analyze_change_impact` to predict what breaks before making a change

Code quality:
- Use `roslyn_find_async_violations` to detect async void / .Result blocking / fire-and-forget
- Use `roslyn_find_disposable_misuse` to catch IDisposable variables declared without using
- Use `roslyn_get_diagnostics` to get compiler errors/warnings for a file

After editing files with Edit or Write tools, always call `roslyn_sync_documents` to keep the
Roslyn workspace in sync before running further analysis tools.

VB.NET support is noted in each tool's description — tools that don't support it say so explicitly.
```

## Agent Responsibility: Document Synchronization

DotNetLensMcp maintains an in-memory representation of your solution. When files are modified externally (via Edit/Write tools), the agent must synchronize changes. This applies equally to `.cs` and `.vb` files.

| Action | Call sync_documents? |
|--------|---------------------|
| Used Edit tool to modify `.cs` or `.vb` files | ✅ **Yes** |
| Used Write tool to create new source files | ✅ **Yes** |
| Deleted source files | ✅ **Yes** |
| Used DotNetLensMcp refactoring tools (rename, extract, etc.) | ❌ No (auto-updated) |
| Modified `.csproj` or `.vbproj` files | ❌ No (use `load_solution` instead) |

```
# After editing specific files
sync_documents(filePaths: ["src/MyClass.cs", "src/MyModule.vb"])

# After bulk changes - sync all documents
sync_documents()
```

## Tool Reference

> ✅ full support · ❌ returns `VB_NOT_SUPPORTED` · ⚠️ VB files skipped silently (no error)

### Navigation & Discovery (17 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `get_symbol_info` | Semantic info at position | ✅ | ✅ |
| `go_to_definition` | Jump to symbol definition | ✅ | ✅ |
| `find_references` | All references across solution | ✅ | ✅ |
| `find_implementations` | Interface/abstract implementations | ✅ | ✅ |
| `find_callers` | Impact analysis — who calls this? | ✅ | ✅ |
| `get_type_hierarchy` | Inheritance chain | ✅ | ✅ |
| `search_symbols` | Glob pattern search (`*Handler`, `Get*`) | ✅ | ✅ |
| `semantic_query` | Multi-filter search (async, public, etc.) | ✅ | ✅ |
| `get_type_members` | All members by type name | ✅ | ✅ |
| `get_type_members_batch` | Multiple types in one call | ✅ | ✅ |
| `get_method_signature` | Detailed signature by name | ✅ | ✅ |
| `get_derived_types` | Find all subclasses | ✅ | ✅ |
| `get_base_types` | Full inheritance chain | ✅ | ✅ |
| `get_attributes` | List attributes on a symbol | ✅ | ✅ |
| `get_containing_member` | Enclosing symbol at position | ✅ | ✅ |
| `get_method_overloads` | All overloads of a method | ✅ | ✅ |
| `find_attribute_usages` | Find types/members by attribute | ✅ | ✅ |

### Analysis (11 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `get_diagnostics` | Compiler errors/warnings | ✅ | ✅ |
| `analyze_change_impact` | What breaks if changed? | ✅ | ✅ |
| `check_type_compatibility` | Can A assign to B? | ✅ | ✅ |
| `get_outgoing_calls` | What does this method call? | ✅ | ✅ |
| `find_unused_code` | Dead code detection | ✅ | ✅ |
| `get_complexity_metrics` | Cyclomatic, nesting, LOC, cognitive | ✅ | ✅ |
| `find_circular_dependencies` | Project and namespace cycle detection | ✅ | ✅ |
| `get_missing_members` | Unimplemented interface/abstract members | ✅ | ✅ |
| `analyze_data_flow` | Variable assignments and usage | ✅ | ❌ |
| `analyze_control_flow` | Branching/reachability | ✅ | ❌ |
| `validate_code` | Compile check without writing | ✅ | ✅ |

### Refactoring (15 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `rename_symbol` | Safe rename across solution | ✅ | ✅ |
| `change_signature` | Preview adding, removing or reordering parameters, with the call sites to update (does not edit files) | ✅ | ❌ |
| `extract_method` | Extract with data flow analysis | ✅ | ❌ |
| `extract_interface` | Generate interface from class | ✅ | ❌ |
| `organize_usings` | Sort and remove unused | ✅ | ❌ |
| `organize_usings_batch` | Batch organize across project | ✅ | ⚠️ |
| `format_document_batch` | Batch format files in project | ✅ | ✅ |
| `get_code_actions_at_position` | All Roslyn refactorings at position | ✅ | ❌ |
| `apply_code_action_by_title` | Apply any refactoring by title | ✅ | ❌ |
| `implement_missing_members` | Generate interface stubs | ✅ | ❌ |
| `encapsulate_field` | Field to property | ✅ | ❌ |
| `inline_variable` | Inline temp variable | ✅ | ❌ |
| `extract_variable` | Extract expression to variable | ✅ | ❌ |
| `get_code_fixes` / `apply_code_fix` | Diagnostic-driven fixes | ✅ | ❌ |

### Code Generation (3 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `add_null_checks` | Generate ArgumentNullException guards | ✅ | ❌ |
| `generate_equality_members` | Equals/GetHashCode/operators | ✅ | ❌ |
| `generate_constructor` | Generate constructor from fields/properties | ✅ | ❌ |

### Compound Tools (6 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `get_type_overview` | Full type info in one call | ✅ | ✅ |
| `analyze_method` | Signature + callers + outgoing calls + location | ✅ | ✅ |
| `get_file_overview` | File summary with diagnostics | ✅ | ✅ |
| `get_method_source` | Source code by name | ✅ | ✅ |
| `get_method_source_batch` | Multiple method sources in one call | ✅ | ✅ |
| `get_instantiation_options` | How to create a type | ✅ | ✅ |

### Discovery (2 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `get_di_registrations` | Scan DI service registrations | ✅ | ⚠️ |
| `find_reflection_usage` | Detect reflection/dynamic usage | ✅ | ⚠️ |

### Quality Analysis (10 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `find_large_classes` | Types exceeding member-count or line-count thresholds | ✅ | ✅ |
| `get_public_api_surface` | Enumerate all public/protected types and members | ✅ | ✅ |
| `get_operators` | User-defined operators and conversions on a type | ✅ | ✅ |
| `find_obsolete_usage` | Every `[Obsolete]` call site grouped by severity | ✅ | ✅ |
| `get_call_graph` | BFS caller/callee graph, depth-bounded, cycle-safe | ✅ | ✅ |
| `find_async_violations` | `async void`, `.Result`/`.Wait()` blocking, fire-and-forget | ✅ | ✅ |
| `find_disposable_misuse` | `IDisposable` variables declared without `using` | ✅ | ✅ |
| `find_event_subscribers` | All `+=`/`-=` handlers for an event | ✅ | ✅ |
| `find_naming_violations` | PascalCase, `_field`, `IInterface` convention checks | ✅ | ⚠️ |
| `find_god_objects` | Large types with high outgoing namespace coupling | ✅ | ⚠️ |

### Decompilation (2 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `peek_il` | Disassemble a method from a referenced assembly to MSIL bytecode | ✅ | ✅ |
| `inspect_external_assembly` | Browse the public API surface of any referenced assembly | ✅ | ✅ |

### Infrastructure (8 tools)

| Tool | Description | ![C#][cs] | ![VB.NET][vb] |
|------|-------------|:---------:|:-------------:|
| `health_check` | Server status | ✅ | ✅ |
| `load_solution` | Load `.sln`/`.slnx` (mixed-language solutions supported); in daemon mode, a relative path or a folder also works | ✅ | ✅ |
| `sync_documents` | Sync file changes into loaded solution | ✅ | ✅ |
| `get_project_structure` | Solution structure (shows language per project) | ✅ | ✅ |
| `dependency_graph` | Project dependencies | ✅ | ✅ |
| `get_nuget_dependencies` | NuGet package listing per project | ✅ | ✅ |
| `get_source_generators` | List active source generators | ✅ | ✅ |
| `get_generated_code` | View generated source code | ✅ | ✅ |

## Architecture

```
MCP Client (AI Agent)                   LSP Client (editor, Claude Code)
        | stdin/stdout (JSON-RPC 2.0)           | stdin/stdout (LSP)
        v                                       v
   DotNetLensMcp                           DotNetLensLsp (experimental)
   - MCP protocol handling                 - Document sync, diagnostics,
   - 74-tool catalog                         definition, references
   - No-solution answers in-process        - No Roslyn reference
        |                                       |
        +------ named pipe (StreamJsonRpc) -----+
                          |  one pipe per solution and server version
                          v
                  DotNetLensDaemon
                  - One FIFO request queue for every client
                  - 74 tools (McpToolCallHandler), VB.NET language guards
                  - Unsaved editor text per client
                          |
                          v
             Microsoft.CodeAnalysis (Roslyn)
               - MSBuildWorkspace
               - Microsoft.CodeAnalysis.CSharp
               - Microsoft.CodeAnalysis.VisualBasic   ← VB.NET support
               - SemanticModel / SymbolFinder
```

With `DOTNET_LENS_IN_PROCESS=1`, `DotNetLensMcp` runs the tools on its own Roslyn workspace and starts no daemon. See [Shared Daemon](#shared-daemon).

## Development

### Project Structure

| File / Folder | Purpose |
|--------------|---------|
| `src/Directory.Build.props` | Shared MSBuild properties for the `src/` projects (product `<Version>`, TFM, language version, Roslyn version, Source Link) |
| `src/DotNetLens.Core/` | Library: Roslyn workspace and all analysis code (`DotNetLens.Core.csproj`) |
| `src/DotNetLens.Mcp/` | Executable: MCP front-end; builds `DotNetLensMcp.dll` and the `dotnetlens` tool (`DotNetLens.Mcp.csproj`, holds the release notes) |
| `src/DotNetLens.Contracts/` | Library: the front-end/daemon contract (`IDaemonService`, `IDaemonEvents`, DTOs), pipe names, daemon connect-or-start (`DaemonConnector`) and detached launch (`DaemonLauncher`), log path. No Roslyn reference |
| `src/DotNetLens.Daemon/` | Executable: the shared daemon, `DotNetLensDaemon.dll`. Holds one Roslyn workspace per solution and serves it to every front-end over a named pipe, on one FIFO request queue; tracks each client's unsaved editor text. Ships next to `DotNetLensMcp.dll` and `DotNetLensLsp.dll` |
| `src/DotNetLens.Lsp/` | Executable (experimental, not packed or published): LSP stdio front-end that serves C#/VB diagnostics, go-to-definition, find-references, go-to-implementation, hover, document symbols, workspace symbols and call hierarchy (incoming and outgoing calls) from the shared daemon. Its code uses only `DotNetLens.Contracts`, not Roslyn; builds `DotNetLensLsp.dll`. Not part of the 74 MCP tools |
| `src/DotNetLens.Core/RoslynService.cs` | Core workspace service, language helpers, compilation cache, source-generator handling |
| `src/DotNetLens.Core/RoslynService/Language/` | C#/VB strategy-pattern implementations; language-specific helpers |
| `src/DotNetLens.Core/RoslynService/Navigation/` | Symbol navigation tools (C#+VB) |
| `src/DotNetLens.Core/RoslynService/Analysis/` | Diagnostics, project structure, organize/format tools |
| `src/DotNetLens.Core/RoslynService/Refactoring/` | Refactoring tools (C# only, guarded) |
| `src/DotNetLens.Core/RoslynService/CodeActions/` | Code actions (C# only, guarded) |
| `src/DotNetLens.Core/RoslynService/CodeGeneration/` | Code generation tools (C# only, guarded) |
| `src/DotNetLens.Core/RoslynService/Compound/` | Data/control-flow compound tools (C# only, guarded) |
| `src/DotNetLens.Core/RoslynService/TypeDiscovery/` | Type/member queries (C#+VB) |
| `src/DotNetLens.Core/RoslynService/Discovery/` | Discovery tools for attributes, DI, reflection, packages, and source generators |
| `src/DotNetLens.Core/RoslynService/QualityAnalysis/` | Quality analysis tools — large classes, god objects, naming, async/disposable violations, call graph, etc. |
| `src/DotNetLens.Core/RoslynService/Decompilation/` | ILSpy-backed tools — peek IL, inspect external assembly; `PEFileCache`, `IlDisassemblerAdapter` helpers |
| `src/DotNetLens.Core/RoslynService/Editor/` | Typed, protocol-neutral editor API that the daemon serves to the LSP front-end: `EditorApi.cs` (set document text, diagnostics, definitions, references) and `EditorNavigation.cs` (hover, document and workspace symbols, implementations, call hierarchy) |
| `src/DotNetLens.Core/Tools/McpToolCallHandler.cs`, `ToolArguments.cs` | Tool routing and argument mapping, shared by the in-process host and the daemon |
| `src/DotNetLens.Contracts/FileUri.cs`, `SolutionLocator.cs` | `file:` URI ↔ path conversion; deterministic solution discovery for front-ends |
| `src/DotNetLens.Mcp/McpServer.cs` | MCP protocol loop and JSON-RPC handling |
| `src/DotNetLens.Mcp/ToolCatalog.cs` | MCP tool definitions and input schemas |
| `src/DotNetLens.Mcp/IToolHost.cs`, `InProcessToolHost.cs`, `DaemonToolHost.cs` | Where MCP tool calls run: on the shared daemon (default; reconnects when the daemon stops), or in the MCP server process (`DOTNET_LENS_IN_PROCESS=1`) |
| `tools/lsp-probe/Invoke-LspProbe.ps1` | Runs a headless Claude Code session with the LSP server as a dev plugin and keeps the wire log, the transcripts and the daemon log; stops the daemon it started at the end |
| `src/DotNetLens.Core/ErrorCodes.cs` | Structured error code constants (includes `VB_NOT_SUPPORTED`; `AMBIGUOUS_TYPE`, which lists the candidates when a type name matches several types; `AMBIGUOUS_METHOD`, which lists a method's overloads when a tool that takes a method name gets no `overloadIndex`; and `PROJECT_NOT_FOUND`, which lists the project names) |

### Adding New Tools

1. **Add method to the appropriate `src/DotNetLens.Core/RoslynService/<Category>/` file**:
```csharp
public async Task<object> YourToolAsync(string filePath, int? param = null)
{
    EnsureSolutionLoaded();

    // Guard VB.NET if the tool uses C#-specific syntax APIs
    if (await GetCSharpOnlyToolErrorAsync(filePath, "your_tool") is { } unsupportedLanguageError)
        return unsupportedLanguageError;

    // Your logic...
    return CreateSuccessResponse(
        data: new { /* results */ },
        suggestedNextTools: new[] { "next_tool_hint" }
    );
}
```

2. **Add tool definition** to `src/DotNetLens.Mcp/ToolCatalog.cs`

3. **Add routing** in `src/DotNetLens.Core/Tools/McpToolCallHandler.cs`. The in-process host and the daemon both route through it, so the tool works in both modes

4. **Write tests** — add a VB.NET variant in `tests/DotNetLensMcp.Tests/VbNetTests.cs` if the tool should support VB.NET, or assert `VB_NOT_SUPPORTED` if it should not. `ToolCatalogTests` verifies catalog entries are routed.

### VB.NET Guard Pattern

All C# syntax-level tools use a document-language guard immediately after `EnsureSolutionLoaded()`:

```csharp
if (await GetCSharpOnlyToolErrorAsync(filePath, "tool_name") is { } unsupportedLanguageError)
    return unsupportedLanguageError;
```

The guard resolves the Roslyn `Document` and checks `document.Project.Language`, with a `.vb` path fallback only when the document cannot be resolved. `VbNotSupportedResponse` returns a structured error with code `VB_NOT_SUPPORTED` and a descriptive message explaining which tools do support VB.NET.

### Running Tests

```bash
# All tests
dotnet test

# VB.NET tests only
dotnet test --filter "FullyQualifiedName~VbNetTests"
```

The VB.NET integration tests load `tests/DotNetLensMcp.Tests/TestSolutions/VbNetSample/` (a standalone VB.NET library) and `TestSolutions/MixedSample/` (a C# project that references a VB.NET project). `CrossLanguageTests` checks that navigation from C# code reaches the VB.NET declarations. `OverloadAndConversionTests` uses its overloads (`CsSample/TextJoiner.cs`) and VB.NET structure (`VbNetSample/Measurement.vb`), and `CallGraphShapeTests` its call diamond and cycle (`CsSample/CallShapes.cs`). `MultiTargetTests` loads `TestSolutions/MultiTarget/`, one project that targets net8.0 and net10.0, and checks that tools report what its files declare and reference once, not once per target. `RazorTests` loads `TestSolutions/RazorSample/`, a Razor class library whose C# code uses a component from a `.razor` file. Restore these fixtures the same way. Restore it once (`dotnet restore tests/DotNetLensMcp.Tests/TestSolutions/MultiTarget/MultiTarget.sln`) before you run the tests; like the other fixtures, its `obj` folder is not committed.

## Credits

- **[sharplens-mcp](https://github.com/pzalutski-pixel/sharplens-mcp)** by Peter Zalutski — core MCP server architecture, Roslyn workspace integration, and C# analysis tools that this project is forked from.
- **[roslyn-codelens-mcp](https://github.com/MarcelRoozekrans/roslyn-codelens-mcp)** by Marcel Roozekrans — ILSpy-backed decompilation tools (`roslyn_peek_il`, `roslyn_inspect_external_assembly`) ported into this fork.
- **[ILSpy / ICSharpCode.Decompiler](https://github.com/icsharpcode/ILSpy)** — MSIL disassembly engine (MIT).

## License

Apache 2.0 — See [LICENSE](LICENSE) and [NOTICE](NOTICE) for details.
