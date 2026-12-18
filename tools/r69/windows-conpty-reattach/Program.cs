using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Pipes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Runtime.Versioning;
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
        // The actual owned native terminal child produces the result only
        // after the second client has reattached and sent its fixed input.
        if (count == 2)
        {
            var result = Path.Combine(Environment.CurrentDirectory, "result.csv");
            using var stream = new FileStream(result,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            using var writer = new StreamWriter(stream,new UTF8Encoding(false),leaveOpen:true);
            writer.NewLine = "\n";
            writer.WriteLine("n,square,cube");
            for (int n=1;n<=128;n++) writer.WriteLine(FormattableString.Invariant($"{n},{n*n},{n*n*n}"));
            writer.Flush(); stream.Flush(flushToDisk:true);
        }
        Console.WriteLine($"[r69:{Environment.ProcessId}:{count}]");
    }
    if (Console.ReadKey(intercept: true).KeyChar != 'q')
        return 4;
    Console.WriteLine("[r69-final-output]");
    return 0;
}

[SupportedOSPlatform("windows")]
static async Task<int> RunSupervisor()
{
    var executable = Environment.ProcessPath!;
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token = deadline.Token;
    var configuredAttempt = Environment.GetEnvironmentVariable("R84_CONPTY_ATTEMPT");
    var attempt = configuredAttempt is null ? Guid.NewGuid().ToString("N") : configuredAttempt;
    Require(Guid.TryParseExact(attempt, "N", out var attemptIdentity) && attemptIdentity != Guid.Empty &&
        attempt == attemptIdentity.ToString("N"), "INVALID_OWNED_ATTEMPT");
    var pipe = $"suprachat-r69-{attempt}";
    var root=Path.Combine(Path.GetTempPath(),"sc-r84-conpty-"+attempt);
    Directory.CreateDirectory(root);
    var product=Path.Combine(root,"result.csv");
    var output = Channel.CreateUnbounded<string>();
    var terminal = new WindowsInteractiveTerminal(executable, "child", root,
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
        VerifyDrainFaults();
        var childPid = await ReadMarker(0);
        Require(!File.Exists(product),"PRODUCT_BEFORE_INPUT");
        await ServeClient("first", 1);
        Require(!terminal.Completion.IsCompleted, "child_exited_between_clients");
        Require(!File.Exists(product),"PRODUCT_BEFORE_REATTACH");
        await ServeClient("second", 2);
        Require(File.Exists(product),"ACTUAL_PRODUCT_MISSING");
        var raw=File.ReadAllBytes(product);
        var lines=File.ReadAllLines(product);
        Require(lines.Length==129 && lines[0]=="n,square,cube","PRODUCT_SHAPE");
        for(int n=1;n<=128;n++)
        {
            var cols=lines[n].Split(',');
            Require(cols.Length==3 && int.Parse(cols[0],CultureInfo.InvariantCulture)==n &&
                int.Parse(cols[1],CultureInfo.InvariantCulture)==checked(n*n) &&
                int.Parse(cols[2],CultureInfo.InvariantCulture)==checked(n*n*n),"INDEPENDENT_PRODUCT_ORACLE");
        }
        Require(terminal.Send("q"), "exit_input_refused");
        Require(await terminal.Completion.WaitAsync(token) == 0, "child_exit_failed");
        Require(terminal.ScopeEmptyObserved, "NATIVE_SCOPE_NOT_EMPTY_AFTER_EXIT");
        Require(terminal.OutputState == ConPtyOutputState.Eof, "NATIVE_OUTPUT_EOF_UNOBSERVED");
        while (output.Reader.TryRead(out var chunk)) buffered += chunk;
        Require(buffered.Contains("[r69-final-output]", StringComparison.Ordinal), "NATIVE_FINAL_OUTPUT_MISSING");
        Require(!terminal.Send("x"),"POST_EXIT_INPUT_ADMITTED");
        Require(File.ReadAllBytes(product).SequenceEqual(raw),"PRODUCT_REPLACED");
        var digest=Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        await VerifyOwnedStop(executable, root, token);
        var target=Environment.GetEnvironmentVariable("R84_CONPTY_OUTPUT");
        if(!string.IsNullOrWhiteSpace(target))
        {
            var checkout = Environment.GetEnvironmentVariable("R84_CONPTY_CHECKOUT");
            Require(checkout is null || Regex.IsMatch(checkout, @"\A[0-9a-f]{40}\z"), "INVALID_CHECKOUT_REVISION");
            static string DigestFile(string path)
            {
                using var input = File.OpenRead(path);
                return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
            }
            var dest=Path.GetFullPath(target);
            Require(!Directory.Exists(dest),"OWNED_OUTPUT_MUST_BE_NEW");
            Directory.CreateDirectory(dest);
            File.Copy(product,Path.Combine(dest,"result.csv"));
            File.WriteAllText(Path.Combine(dest,"receipt.json"),JsonSerializer.Serialize(new {
                schema="suprachat-r84-native-conpty-product/v1", result="PASS",
                native_conpty=true,separate_clients=true,same_owned_child=true,
                wrong_attempt_refused=true,duplicate_attach_refused=true,duplicate_input_refused=true,
                post_exit_input_refused=true,no_product_before_reattach=true,exit_observed=true,exit_code=0,
                terminal_completion_observed=true,scope_empty_after_exit=true,scope_empty_after_stop=true,
                output_eof_after_exit=true,output_eof_after_stop=true,final_output_observed=true,
                read_fault_refused=true,receiver_fault_refused=true,
                rows=128,result_sha256=digest,attempt_id=attempt,
                qualification_identity=new {
                    schema="suprachat-conpty-qualification-identity/v1",
                    checkout_sha=checkout,apphost_sha256=DigestFile(executable),
                    managed_sha256=DigestFile(typeof(FaultingReader).Assembly.Location),
                    runtime_version=Environment.Version.ToString(),windows_build=Environment.OSVersion.Version.Build
                },
                production_authority=false,product_integration="NOT_TESTED",host_reboot="NOT_TESTED"
            },new JsonSerializerOptions{WriteIndented=true}));
        }
        Console.WriteLine("PASS distinct_client_processes same_child wrong_attempt_refused duplicate_refused exit_and_pipe_cleanup");
        Console.WriteLine("R84_ACTUAL_CONPTY_PRODUCT_PASS");
        Console.WriteLine("CONPTY_OWNED_SCOPE_PASS clean_exit=true scoped_stop=true");
        Console.WriteLine("CONPTY_DRAIN_WITNESS_PASS eof=true final_output=true read_fault_distinct=true receiver_fault_distinct=true");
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
                        case "input" when attached && sent:
                            reply = "duplicate_input";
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
        // Only the fresh runner-owned directory is eligible for cleanup.
        Directory.Delete(root,recursive:true);
    }
}

[SupportedOSPlatform("windows")]
static async Task VerifyOwnedStop(string executable, string root, CancellationToken token)
{
    var started = Channel.CreateUnbounded<string>();
    var terminal = new WindowsInteractiveTerminal(executable, "child", root, null, 100, 20,
        chunk => started.Writer.TryWrite(chunk));
    try
    {
        var buffer = "";
        while (!Regex.IsMatch(buffer, @"\[r69:\d+:0\]"))
        {
            Require(buffer.Length < 8192, "STOP_FIXTURE_START_UNOBSERVED");
            buffer += await started.Reader.ReadAsync(token);
        }
        terminal.Stop();
        Require(await terminal.Completion.WaitAsync(token) == 1 && terminal.ScopeEmptyObserved &&
            terminal.OutputState == ConPtyOutputState.Eof &&
            !terminal.Send("x"), "NATIVE_SCOPE_STOP_UNVERIFIED");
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

static void VerifyDrainFaults()
{
    using var broken = new FaultingReader(new IOException("synthetic EOF", unchecked((int)0x8007006D)));
    Require(WindowsInteractiveTerminal.DrainOutput(broken, _ => { }) == ConPtyOutputState.Eof,
        "NATIVE_BROKEN_PIPE_NOT_EOF");
    using var fault = new FaultingReader(new IOException("synthetic read fault", unchecked((int)0x80070005)));
    Require(WindowsInteractiveTerminal.DrainOutput(fault, _ => { }) == ConPtyOutputState.ReadFailed,
        "NATIVE_READ_FAULT_REPORTED_AS_EOF");
    using var receiver = new StringReader(new string('x', 5000));
    Require(WindowsInteractiveTerminal.DrainOutput(receiver, _ => throw new IOException("synthetic receiver fault",
                unchecked((int)0x8007006D))) == ConPtyOutputState.ReceiverFailed && receiver.Peek() == -1,
        "NATIVE_RECEIVER_FAULT_REPORTED_AS_EOF_OR_DRAIN_ABANDONED");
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
    await Expect("input", "duplicate_input");
    return 0;
}

static void Require(bool condition, string reason)
{
    if (!condition)
        throw new InvalidOperationException(reason);
}

sealed class FaultingReader(IOException fault) : TextReader
{
    public override int Read(char[] buffer, int index, int count) => throw fault;
}
