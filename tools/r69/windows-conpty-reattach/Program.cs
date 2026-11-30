using System.Diagnostics;
using System.IO.Pipes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using SupraChat.Core;

if (!WindowsInteractiveTerminal.IsSupported)
{
    Console.WriteLine("NOT_RUN unsupported_windows");
    return 77;
}

try
{
    return args switch
    {
        ["child"] => RunChild(),
        ["client", var pipe, var scenario] => await RunClient(pipe, scenario),
        [] => await RunSupervisor(),
        _ => 2
    };
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL {error.GetType().Name}: {error.Message}");
    return 1;
}

static int RunChild()
{
    Console.WriteLine($"[r69:{Environment.ProcessId}:0]");
    for (var count = 1; count <= 2; count++)
    {
        if (Console.ReadKey(intercept: true).KeyChar != 'x')
            return 3;
        Console.WriteLine($"[r69:{Environment.ProcessId}:{count}]");
    }
    return Console.ReadKey(intercept: true).KeyChar == 'q' ? 0 : 4;
}

static async Task<int> RunSupervisor()
{
    var executable = Environment.ProcessPath!;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = deadline.Token;
    var pipe = $"suprachat-r69-{Guid.NewGuid():N}";
    var output = Channel.CreateUnbounded<string>();
    var terminal = new WindowsInteractiveTerminal(executable, "child", AppContext.BaseDirectory,
        null, 100, 20, chunk => output.Writer.TryWrite(chunk));
    var buffered = "";
    var marker = new Regex(@"\[r69:(\d+):([012])\]");

    async Task<string> ReadMarker(int expectedCount)
    {
        while (true)
        {
            var match = marker.Match(buffered);
            if (match.Success)
            {
                buffered = buffered[(match.Index + match.Length)..];
                Require(match.Groups[2].Value == expectedCount.ToString(), "unexpected_child_sequence");
                return match.Groups[1].Value;
            }

            Require(buffered.Length < 8192, "unexpected_child_output");
            buffered += await output.Reader.ReadAsync(token);
        }
    }

    try
    {
        var childPid = await ReadMarker(0);
        await ServeClient("first", 1);
        Require(!terminal.Completion.IsCompleted, "child_exited_between_clients");
        await ServeClient("second", 2);
        Require(terminal.Send("q"), "exit_input_refused");
        Require(await terminal.Completion.WaitAsync(token) == 0, "child_exit_failed");
        Console.WriteLine("PASS distinct_client_processes same_child wrong_attempt_refused duplicate_refused exit_and_pipe_cleanup");
        return 0;

        async Task ServeClient(string scenario, int count)
        {
            using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("client");
            start.ArgumentList.Add(pipe);
            start.ArgumentList.Add(scenario);
            using var client = Process.Start(start)!;
            try
            {
                await server.WaitForConnectionAsync(token);
                using var reader = new StreamReader(server, leaveOpen: true);
                await using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
                var attached = false;
                var sent = false;
                while (await reader.ReadLineAsync(token) is { } request)
                {
                    string reply;
                    switch (request)
                    {
                        case "attach wrong":
                            reply = "wrong_attempt";
                            break;
                        case "attach fixture" when attached:
                            reply = "duplicate";
                            break;
                        case "attach fixture":
                            attached = true;
                            reply = "attached";
                            break;
                        case "input" when attached && !sent:
                            sent = true;
                            Require(terminal.Send("x"), "fixture_input_refused");
                            Require(await ReadMarker(count) == childPid, "child_identity_changed");
                            reply = "observed";
                            break;
                        default:
                            reply = "refused";
                            break;
                    }

                    await writer.WriteLineAsync(reply.AsMemory(), token);
                }

                await client.WaitForExitAsync(token);
                Require(client.ExitCode == 0 && sent, "client_failed");
            }
            finally
            {
                if (!client.HasExited)
                {
                    client.Kill();
                    await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
    }
    finally
    {
        if (!terminal.Completion.IsCompleted)
        {
            terminal.Stop();
            await terminal.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}

static async Task<int> RunClient(string pipeName, string scenario)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var token = deadline.Token;
    using var connection = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    await connection.ConnectAsync(token);
    using var reader = new StreamReader(connection, leaveOpen: true);
    await using var writer = new StreamWriter(connection, leaveOpen: true) { AutoFlush = true };

    async Task Expect(string request, string expected)
    {
        await writer.WriteLineAsync(request.AsMemory(), token);
        Require(await reader.ReadLineAsync(token) == expected, expected);
    }

    Require(scenario is "first" or "second", "unknown_scenario");
    if (scenario == "first")
    {
        await Expect("attach wrong", "wrong_attempt");
        await Expect("input", "refused");
    }

    await Expect("attach fixture", "attached");
    await Expect("attach fixture", "duplicate");
    await Expect("input", "observed");
    return 0;
}

static void Require(bool condition, string reason)
{
    if (!condition)
        throw new InvalidOperationException(reason);
}
