using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FluentAssertions;
using Xunit;

namespace DotNetLensMcp.Tests;

/// <summary>
/// <c>notifications/cancelled</c> on the MCP server's message loop. Claude Code sends it, for
/// example, when a tool call outlasts <c>MCP_TOOL_TIMEOUT</c>.
/// </summary>
public class McpCancellationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task CanceledRunningCall_StopsAndIsNotAnswered_AndTheNextCallIs()
    {
        await using var session = Session.Start();

        session.Send(Call(1, SlowHost.SlowTool));
        await session.Host.SlowCallStarted.Task.WaitAsync(Wait);
        session.Send(Cancel(1));
        session.Send(Call(2, SlowHost.FastTool));

        (await session.NextResponseAsync())["id"]!.GetValue<int>().Should().Be(2, "call 1 was canceled and gets no response");
        session.Host.SlowCallCanceled.Task.IsCompleted.Should().BeTrue("the token reached the tool host");
    }

    [Fact]
    public async Task CanceledQueuedCall_NeverStarts()
    {
        await using var session = Session.Start();

        session.Send(Call(1, SlowHost.SlowTool));
        await session.Host.SlowCallStarted.Task.WaitAsync(Wait);
        session.Send(Call(2, SlowHost.FastTool));
        session.Send(Cancel(2));
        session.Send(Cancel(1));
        session.Send(Call(3, SlowHost.FastTool));

        (await session.NextResponseAsync())["id"]!.GetValue<int>().Should().Be(3);
        session.Host.Calls.Should().Equal(SlowHost.SlowTool, SlowHost.FastTool);
        session.Host.FastCallIds.Should().Equal(3);
    }

    [Fact]
    public async Task CancellationForAnUnknownRequest_IsIgnored()
    {
        await using var session = Session.Start();

        session.Send(Cancel(99));
        session.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{}}""");
        session.Send(Call(1, SlowHost.FastTool));

        (await session.NextResponseAsync())["id"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task MessagesReadBeforeEndOfInput_AreStillAnswered()
    {
        var session = Session.Start();
        session.Send(Call(1, SlowHost.FastTool));
        session.Send(Call(2, SlowHost.FastTool));

        await session.DisposeAsync();

        session.Responses.Select(r => r["id"]!.GetValue<int>()).Should().Equal(1, 2);
    }

    private static string Call(int id, string tool) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject { ["id"] = id } },
        }.ToJsonString();

    private static string Cancel(int id) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/cancelled",
            ["params"] = new JsonObject { ["requestId"] = id, ["reason"] = "test" },
        }.ToJsonString();

    /// <summary>A server running on in-memory stdin and stdout.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly LineReader _input = new();
        private readonly LineWriter _output = new();
        private readonly McpServer _server;
        private readonly Task _run;
        private readonly List<JsonNode> _responses = [];

        private Session()
        {
            _server = new McpServer(Host);
            _run = _server.RunAsync(_input, _output);
        }

        public SlowHost Host { get; } = new();

        /// <summary>The responses read so far, and after disposal every response.</summary>
        public IReadOnlyList<JsonNode> Responses => _responses;

        public static Session Start() => new();

        public void Send(string line) => _input.Lines.Writer.TryWrite(line);

        public async Task<JsonNode> NextResponseAsync()
        {
            var response = JsonNode.Parse(await _output.Lines.Reader.ReadAsync().AsTask().WaitAsync(Wait))!;
            _responses.Add(response);
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            _input.Lines.Writer.TryComplete();
            Host.Release();
            await _run.WaitAsync(Wait);
            while (_output.Lines.Reader.TryRead(out var line))
                _responses.Add(JsonNode.Parse(line)!);
            _server.Dispose();
        }
    }

    private sealed class LineReader : TextReader
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();

        public override async Task<string?> ReadLineAsync()
        {
            while (await Lines.Reader.WaitToReadAsync())
            {
                if (Lines.Reader.TryRead(out var line))
                    return line;
            }

            return null;
        }
    }

    private sealed class LineWriter : TextWriter
    {
        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();

        public override Encoding Encoding => Encoding.UTF8;

        public override Task WriteLineAsync(string? value)
        {
            Lines.Writer.TryWrite(value ?? string.Empty);
            return Task.CompletedTask;
        }

        public override Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// A tool host with one tool that waits until its call is canceled or the host is released,
    /// and one that answers at once.
    /// </summary>
    private sealed class SlowHost : IToolHost
    {
        public const string SlowTool = "roslyn_find_unused_code";
        public const string FastTool = "roslyn_health_check";

        private readonly List<string> _calls = [];
        private readonly List<int> _fastCallIds = [];
        private readonly CancellationTokenSource _released = new();

        public TaskCompletionSource SlowCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SlowCallCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_calls)
                    return [.. _calls];
            }
        }

        public IReadOnlyList<int> FastCallIds
        {
            get
            {
                lock (_calls)
                    return [.. _fastCallIds];
            }
        }

        public void Release() => _released.Cancel();

        public async Task<object> CallToolAsync(string name, ToolArguments arguments, CancellationToken ct = default)
        {
            lock (_calls)
            {
                _calls.Add(name);
                if (name == FastTool)
                    _fastCallIds.Add(arguments.RequiredInt32("id"));
            }

            if (name == SlowTool)
            {
                SlowCallStarted.TrySetResult();
                using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _released.Token);
                try
                {
                    await Task.Delay(Timeout.Infinite, either.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    SlowCallCanceled.TrySetResult();
                    throw;
                }
                catch (OperationCanceledException)
                {
                }
            }

            return new { success = true };
        }

        public void Dispose() => _released.Dispose();
    }
}
