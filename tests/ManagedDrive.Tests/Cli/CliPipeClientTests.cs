using System.Diagnostics;
using System.IO.Pipes;
using ManagedDrive.Cli.Core;

namespace ManagedDrive.Tests;

public sealed class CliPipeClientTests : IDisposable
{
    /// <summary>
    /// Read and write timeout for tests that expect an answer. Only there to keep a broken test
    /// from hanging, so it is far above what a loaded machine needs.
    /// </summary>
    private static readonly TimeSpan AnswerExpectedTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Read and write timeout for tests whose subject is the timeout itself.
    /// </summary>
    private static readonly TimeSpan AbandonTimeout = TimeSpan.FromMilliseconds(200);

    public CliPipeClientTests()
    {
        CliPipeClient.TestPipeNameOverride = $"ManagedDrive-Test-Cli-{Guid.NewGuid()}";
        CliPipeClient.TestReadTimeoutOverride = AnswerExpectedTimeout;
    }

    public void Dispose()
    {
        CliPipeClient.TestPipeNameOverride = null;
        CliPipeClient.TestReadTimeoutOverride = null;
        CliPipeClient.TestConnectTimeoutOverride = null;
        CliPipeClient.TestTrace = null;
        CliPipeClient.TestCurrentUserSidOverride = null;
    }

    [Fact]
    public async Task TrySend_ServerRespondsPromptly_ReturnsTrueWithDeserializedResponse()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;
        var expected = new CliResponse(true, "Mounted R:.", null, 0);

        await using var server = new EchoingCliServer(pipeName, expected);
        var serverTask = server.RunOnceAsync();

        var connected = CliPipeClient.TrySend(["mount", "R:"], out var response);

        await serverTask;
        Assert.True(connected);
        Assert.Equal(expected.Success, response.Success);
        Assert.Equal(expected.Message, response.Message);
        Assert.Equal(expected.ExitCode, response.ExitCode);
    }

    /// <summary>
    /// A response longer than the old 64K-character limit is read in full.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task TrySend_ResponseLargerThanOldLimit_ReturnsFullResponse()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;

        // Escaped line breaks and non-ASCII characters make the serialized line several times the
        // message length, well past the 64K characters the client used to accept.
        var message = string.Concat(Enumerable.Repeat("目录/文件.txt\r\n", 20_000));
        var expected = new CliResponse(true, message, null, 0);
        Assert.True(CliPipeProtocol.SerializeResponse(expected).Length > 64 * 1024);

        await using var server = new EchoingCliServer(pipeName, expected);
        var serverTask = server.RunOnceAsync();

        var connected = await Task.Factory.StartNew(
            () => (CliPipeClient.TrySend(["ls", "R:\\"], out var r), r),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).WaitAsync(TestContext.Current.CancellationToken);

        await serverTask;
        Assert.True(connected.Item1);
        Assert.True(connected.r.Success);
        Assert.Equal(message, connected.r.Message);
    }

    [Fact(Timeout = 10_000)]
    public async Task TrySend_ServerAcceptsButNeverResponds_ReturnsTrueWithNoResponseFailureWithoutHanging()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;
        CliPipeClient.TestReadTimeoutOverride = AbandonTimeout;

        using var serverCts = new CancellationTokenSource();

        // Constructed synchronously (not inside Task.Run) so the pipe is already listening before
        // TrySend attempts to connect — otherwise a busy thread pool could delay pipe creation past
        // TrySend's fixed Connect timeout, and the test would pass via the "no listener" path
        // instead of exercising the read-timeout path it's meant to verify.
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(serverCts.Token);

            // Accept the connection and read the request, but deliberately never write a
            // response line back — this is the "wedged UI thread" scenario the read timeout
            // guards against.
            using var reader = new StreamReader(server, leaveOpen: true);
            await reader.ReadLineAsync(serverCts.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan, serverCts.Token);
        }, TestContext.Current.CancellationToken);

        var stopwatch = Stopwatch.StartNew();

        var answered = CliPipeClient.TrySend(["list"], out var response);

        stopwatch.Stop();

        // The request was delivered, so the caller must report the failure rather than resend it.
        Assert.True(answered);
        Assert.False(response.Success);
        Assert.Equal(1, response.ExitCode);
        Assert.Equal(CliPipeClient.NoResponseMessage, response.Message);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"TrySend blocked for {stopwatch.Elapsed}; the overridden 200ms read timeout should have cancelled the read.");

        serverCts.Cancel();
        await AwaitIgnoringCancellationAsync(serverTask);
    }

    [Fact(Timeout = 10_000)]
    public async Task TrySend_ServerNeverReadsRequest_ReturnsTrueWithNoResponseFailureWithoutHanging()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;
        CliPipeClient.TestReadTimeoutOverride = AbandonTimeout;

        // A zero-size inbound buffer, as the real server uses, makes the client's write complete
        // only once the server reads. The client can connect to this instance without the server
        // ever waiting for a connection, so nothing ever reads the request.
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0);

        // Stage timestamps from inside TrySend, so a slow run (seen once on CI at 8.3 s against a
        // 200 ms timeout) says which step took the time.
        var trace = new System.Collections.Concurrent.ConcurrentQueue<(string Stage, long Timestamp)>();
        CliPipeClient.TestTrace = (stage, timestamp) => trace.Enqueue((stage, timestamp));

        var startTimestamp = Stopwatch.GetTimestamp();

        // On a dedicated thread so a regression that blocks the write forever still lets the test
        // time out instead of hanging the run. The clock runs inside the delegate: starting the
        // thread can itself stall for seconds on a loaded CI runner (seen: 5.4 s before TrySend
        // began, then 208 ms inside it), and that delay is not TrySend blocking.
        var (answered, response, elapsed) = await Task.Factory.StartNew(
            () =>
            {
                var sw = Stopwatch.StartNew();
                var ok = CliPipeClient.TrySend(["list"], out var r);
                return (ok, r, sw.Elapsed);
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).WaitAsync(TestContext.Current.CancellationToken);

        // The request may still be read and run later, so it must not be reported as undelivered.
        Assert.True(answered);
        Assert.False(response.Success);
        Assert.Equal(1, response.ExitCode);
        Assert.Equal(CliPipeClient.NoResponseMessage, response.Message);
        Assert.True(
            elapsed < TimeSpan.FromSeconds(5),
            $"TrySend blocked for {elapsed}; the overridden 200ms timeout should have abandoned the write. "
            + "Stages (ms since the test started): "
            + string.Join(", ", trace.Select(t =>
                $"{t.Stage}={Stopwatch.GetElapsedTime(startTimestamp, t.Timestamp).TotalMilliseconds:F0}")));
    }

    [Fact(Timeout = 10_000)]
    public async Task TrySend_ServerClosesAfterReadingRequest_ReturnsTrueWithConnectionClosedFailure()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;

        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);

            using var reader = new StreamReader(server, leaveOpen: true);
            await reader.ReadLineAsync(TestContext.Current.CancellationToken);
            server.Disconnect();
        }, TestContext.Current.CancellationToken);

        var answered = CliPipeClient.TrySend(["unmount", "R:"], out var response);

        await serverTask;
        Assert.True(answered);
        Assert.False(response.Success);
        Assert.Equal(1, response.ExitCode);
        Assert.Equal(CliPipeClient.ConnectionClosedMessage, response.Message);
    }

    [Fact(Timeout = 10_000)]
    public async Task TrySend_ServerRespondsWithMalformedJson_ReturnsTrueWithInvalidResponseFailure()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;

        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);

            using var reader = new StreamReader(server, leaveOpen: true);
            await using var writer = new StreamWriter(server, leaveOpen: true);
            writer.AutoFlush = true;
            await reader.ReadLineAsync(TestContext.Current.CancellationToken);
            await writer.WriteLineAsync("{not json");
        }, TestContext.Current.CancellationToken);

        var answered = CliPipeClient.TrySend(["list"], out var response);

        await serverTask;
        Assert.True(answered);
        Assert.False(response.Success);
        Assert.Equal(CliPipeClient.InvalidResponseMessage, response.Message);
    }

    [Fact(Timeout = 10_000)]
    public async Task TrySend_ServerDropsConnectionRightAfterAccepting_DoesNotThrow()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;

        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            server.Disconnect();
        }, TestContext.Current.CancellationToken);

        var answered = false;
        CliResponse? response = null;
        var exception = Record.Exception(() =>
        {
            answered = CliPipeClient.TrySend(["list"], out var r);
            response = r;
        });

        await serverTask;

        // Depending on whether the drop lands before or after the request is written, this is
        // either "not delivered" (false) or a delivered-but-unanswered failure — never a throw.
        Assert.Null(exception);
        Assert.False(answered && response!.Success);
    }

    [Fact]
    public void TrySend_ServerPipeDeniesThisUser_ReturnsTrueWithAccessDeniedFailure()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;

        // Only SYSTEM may connect — this test process's own (non-SYSTEM) user is denied, the same
        // way an elevated or other-user instance's pipe would reject it.
        var security = new PipeSecurity();
        security.AddAccessRule(new(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        using var server = NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);

        var answered = CliPipeClient.TrySend(["list"], out var response);

        Assert.True(answered);
        Assert.False(response.Success);
        Assert.Equal(1, response.ExitCode);
        Assert.Equal(CliPipeClient.AccessDeniedMessage, response.Message);
    }

    [Fact(Timeout = 10_000)]
    public async Task TrySend_ServerPipeOwnedByAnotherUser_ReturnsTrueWithUntrustedServerFailureWithoutSendingRequest()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;

        // The pipe is explicitly owned by this process's user, while the client is told it runs as
        // someone else — so from the client's point of view another, unprivileged user created it.
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new(identity.User!, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        security.SetOwner(identity.User!);
        CliPipeClient.TestCurrentUserSidOverride = new("S-1-5-21-1000000000-2000000000-3000000000-1001");

        using var server = NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            }
            catch (IOException)
            {
                // The client connected and hung up before this accept ran — nothing was sent.
                return null;
            }

            using var reader = new StreamReader(server, leaveOpen: true);
            return await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        var answered = CliPipeClient.TrySend(["mount", "R:", "--password", "secret"], out var response);

        Assert.True(answered);
        Assert.False(response.Success);
        Assert.Equal(1, response.ExitCode);
        Assert.Equal(CliPipeClient.UntrustedServerMessage, response.Message);
        Assert.Null(await serverTask);
    }

    /// <summary>
    /// Verifies a server that only starts listening after the first attempts still gets the
    /// request, once it is up.
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task SendWithRetryAsync_ServerStartsListeningLate_DeliversOnceItIsUp()
    {
        var pipeName = CliPipeClient.TestPipeNameOverride!;
        var expected = new CliResponse(true, "Mounted R:.", null, 0);
        var serverTask = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
            await using var server = new EchoingCliServer(pipeName, expected);
            await server.RunOnceAsync();
        }, TestContext.Current.CancellationToken);

        var response = await CliPipeClient.SendWithRetryAsync(
            ["mount", "R:"], TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50));

        await serverTask;
        Assert.NotNull(response);
        Assert.Equal(expected.Message, response.Message);
    }

    /// <summary>
    /// Verifies retrying stops as soon as the keep-trying check fails, without waiting out the
    /// timeout.
    /// </summary>
    [Fact(Timeout = 20_000)]
    public async Task SendWithRetryAsync_KeepTryingReturnsFalse_ReturnsNullWithoutWaitingOutTheTimeout()
    {
        var checks = 0;
        var stopwatch = Stopwatch.StartNew();

        var response = await CliPipeClient.SendWithRetryAsync(
            ["list"], TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(50), () =>
            {
                checks++;
                return false;
            }).WaitAsync(TestContext.Current.CancellationToken);

        stopwatch.Stop();
        Assert.Null(response);
        Assert.Equal(1, checks);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Retrying took {stopwatch.Elapsed}.");
    }

    /// <summary>
    /// Verifies retrying gives up once the timeout passes with nothing listening.
    /// </summary>
    [Fact(Timeout = 20_000)]
    public async Task SendWithRetryAsync_NothingListensBeforeTheTimeout_ReturnsNull()
    {
        var response = await CliPipeClient.SendWithRetryAsync(
            ["list"], TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50))
            .WaitAsync(TestContext.Current.CancellationToken);

        Assert.Null(response);
    }

    [Fact]
    public async Task WatchAsync_NothingListens_ReturnsNotDelivered()
    {
        var end = await CliPipeClient.WatchAsync(["watch"], _ => { }, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(CliPipeClient.WatchEnd.NotDelivered, end);
    }

    [Fact]
    public async Task WatchAsync_ServerStreamsEvents_PassesThemInOrderUntilCancelled()
    {
        var source = new FakeCliEventSource();
        using var server = StartServer(source);
        var received = new List<CliResponse>();
        var gotThree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var watching = CliPipeClient.WatchAsync(
            ["watch", "--json"],
            response =>
            {
                lock (received)
                {
                    received.Add(response);
                    if (received.Count == 3)
                    {
                        gotThree.SetResult();
                    }
                }
            },
            cts.Token);
        await source.WaitForSubscribersAsync(1);
        source.Raise(new(CliEventNames.Mounted, "R:", DateTimeOffset.Now, "A"));
        source.Raise(new(CliEventNames.SaveCompleted, "R:", DateTimeOffset.Now));
        source.Raise(new(CliEventNames.Unmounted, "R:", DateTimeOffset.Now));
        await gotThree.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await cts.CancelAsync();
        var end = await watching.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(CliPipeClient.WatchEnd.Cancelled, end);
        Assert.All(received, r => Assert.True(r.Success && r.Json));
        Assert.Contains("\"mounted\"", received[0].Message);
        Assert.Contains("\"save-completed\"", received[1].Message);
        Assert.Contains("\"unmounted\"", received[2].Message);
        await source.WaitForSubscribersAsync(0);
    }

    [Fact]
    public async Task WatchAsync_ServerRefuses_ReportsTheFailureAndEnds()
    {
        using var server = StartServer(eventSource: null);
        var received = new List<CliResponse>();

        var end = await CliPipeClient.WatchAsync(["watch"], received.Add, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(CliPipeClient.WatchEnd.Closed, end);
        var refusal = Assert.Single(received);
        Assert.False(refusal.Success);
        Assert.Equal(1, refusal.ExitCode);
    }

    [Fact]
    public async Task WatchAsync_ServerGoesAway_EndsAsClosed()
    {
        var source = new FakeCliEventSource();
        var server = StartServer(source);

        var watching = CliPipeClient.WatchAsync(["watch"], _ => { }, TestContext.Current.CancellationToken);
        await source.WaitForSubscribersAsync(1);
        server.Dispose();

        var end = await watching.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(CliPipeClient.WatchEnd.Closed, end);
    }

    /// <summary>
    /// Starts a real server on this test's pipe and makes the client wait for it: the server only
    /// opens its pipe on a background task, which on a loaded machine can come after the client's
    /// production connect timeout.
    /// </summary>
    /// <param name="eventSource">What feeds <c>watch</c> clients, or <c>null</c> to refuse them.</param>
    /// <returns>The started server.</returns>
    private static ManagedDrive.App.Cli.CliPipeServer StartServer(ICliEventSource? eventSource)
    {
        CliPipeClient.TestConnectTimeoutOverride = AnswerExpectedTimeout;
        var server = new ManagedDrive.App.Cli.CliPipeServer(
            CliPipeClient.TestPipeNameOverride!,
            _ => Task.FromResult(new CliOutcome(true, string.Empty, null, 0)),
            eventSource: eventSource);
        server.Start();
        return server;
    }

    private static async Task AwaitIgnoringCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            // The client side closing its handle while the server awaits more data surfaces as a
            // broken-pipe IOException here; expected once the test tears the server down.
        }
    }

    private sealed class EchoingCliServer(string pipeName, CliResponse response) : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _server = new(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        public async Task RunOnceAsync()
        {
            await _server.WaitForConnectionAsync(TestContext.Current.CancellationToken);

            using var reader = new StreamReader(_server, leaveOpen: true);
            await using var writer = new StreamWriter(_server, leaveOpen: true);
            writer.AutoFlush = true;

            await reader.ReadLineAsync(TestContext.Current.CancellationToken);
            await writer.WriteLineAsync(CliPipeProtocol.SerializeResponse(response));
        }

        public async ValueTask DisposeAsync() => await _server.DisposeAsync();
    }
}
