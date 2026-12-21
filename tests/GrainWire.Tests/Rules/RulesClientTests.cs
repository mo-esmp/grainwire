using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using GrainWire.Rules;
using GrainWire.Rules.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests.RulesBridge;

/// <summary>
/// The client of a room type's rules service, through a handler the test plays: the slots and the timeout, the bound on
/// an answer, the signature, and when a request buffer may go back to the pool.
/// </summary>
public sealed class RulesClientTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(10);

    private static RulesOptions Options(Action<RulesOptions>? more = null)
    {
        RulesOptions options = new() { Url = new Uri("http://rules.test/decide"), Timeout = TimeSpan.FromSeconds(5) };
        more?.Invoke(options);
        return options;
    }

    private static RulesClient Client(HttpMessageHandler handler, Action<RulesOptions>? more = null, ArrayPool<byte>? pool = null) =>
        new("chess", Options(more), handler, pool ?? ArrayPool<byte>.Shared, TimeProvider.System);

    private static RulesRequest Request(string kind = "command", string? state = """{"turn":1}""") =>
        new("chess", "r1", DateTimeOffset.UtcNow, state is null ? null : Encoding.UTF8.GetBytes(state), null,
            new RulesInput(kind) { Player = "alice", Name = "move" });

    private static HttpResponseMessage Ok(string json = """{"state":{"turn":2}}""") =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task A_decision_is_read_and_the_request_has_a_content_length_and_the_full_url()
    {
        Handler handler = new((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://rules.test/decide", request.RequestUri!.ToString());
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            Assert.True(request.Content.Headers.ContentLength > 0);
            Assert.False(request.Headers.Contains(RulesSigner.SignatureHeader));
            return Task.FromResult(Ok());
        });
        using RulesClient client = Client(handler);

        using RulesDecision decision = await client.DecideAsync(Request());
        Assert.Equal("""{"turn":2}""", decision.State.GetRawText());
        Assert.Equal(handler.Bodies[0].Length, handler.Lengths[0]);
        Assert.StartsWith("""{"version":1,"roomType":"chess","roomId":"r1","now":""", Encoding.UTF8.GetString(handler.Bodies[0]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_signed_request_carries_a_signature_over_the_timestamp_and_exactly_the_bytes_sent()
    {
        FakeTimeProvider time = new(DateTimeOffset.FromUnixTimeSeconds(1766311200).AddMilliseconds(999));
        Handler handler = new((_, _) => Task.FromResult(Ok()));
        using RulesClient client = new("chess", Options(o => o.SigningSecret = RulesRooms.Secret), handler, ArrayPool<byte>.Shared, time);

        (await client.DecideAsync(Request())).Dispose();

        IReadOnlyDictionary<string, string> headers = handler.Headers[0];
        Assert.Equal("1766311200", headers[RulesSigner.TimestampHeader]);
        byte[] signed = [.. Encoding.UTF8.GetBytes("1766311200."), .. handler.Bodies[0]];
        string expected = "v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(RulesRooms.Secret), signed));
        Assert.Equal(expected, headers[RulesSigner.SignatureHeader]);
        Assert.Matches("^v1=[0-9a-f]{64}$", headers[RulesSigner.SignatureHeader]);
        Assert.Equal('{', (char)handler.Bodies[0][0]);
    }

    [Fact]
    public async Task A_service_slower_than_the_timeout_fails_with_an_exception_that_says_so()
    {
        Handler handler = new(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Ok();
        });
        using RulesClient client = Client(handler, o => o.Timeout = TimeSpan.FromMilliseconds(200));

        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
        Assert.Equal("The rules service of room type 'chess' did not answer within 0.2 s (RulesOptions.Timeout).", failure.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
    }

    [Fact]
    public async Task A_body_that_stalls_after_the_headers_ends_at_the_timeout()
    {
        StallingStream body = new();
        Handler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }));
        using RulesClient client = Client(handler, o => o.Timeout = TimeSpan.FromMilliseconds(300));

        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
        Assert.Contains("did not answer within 0.3 s", failure.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        Assert.True(body.Reads >= 1);
        Assert.True(body.Disposed, "The answer was not disposed.");
    }

    [Fact]
    public async Task The_wait_for_a_slot_counts_toward_the_timeout_and_a_waiting_call_builds_no_request()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Handler handler = new(async (_, _) =>
        {
            await release.Task;
            return Ok();
        });
        RecordingPool pool = new();
        using RulesClient client = Client(handler, o =>
        {
            o.MaxConcurrentCalls = 1;
            o.Timeout = TimeSpan.FromMilliseconds(300);
        }, pool);

        Task<RulesDecision> first = client.DecideAsync(Request());
        await Polling.Until(() => handler.Calls == 1, "the first call");
        int rented = pool.Rented.Count;

        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
        Assert.Contains("did not answer within 0.3 s", failure.Message, StringComparison.Ordinal);
        Assert.Equal(rented, pool.Rented.Count);
        Assert.Equal(1, handler.Calls);

        // The first one ends, past its timeout or not, and gives its slot back.
        release.SetResult();
        try
        {
            (await first.WaitAsync(s_wait)).Dispose();
        }
        catch (RulesServiceException)
        {
        }

        (await client.DecideAsync(Request()).WaitAsync(s_wait)).Dispose();
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Calls_over_the_limit_wait_and_then_run_and_one_more_than_may_wait_fails_at_once()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0;
        int most = 0;
        Handler handler = new(async (_, _) =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            await release.Task;
            Interlocked.Decrement(ref running);
            return Ok();
        });
        using RulesClient client = Client(handler, o =>
        {
            o.MaxConcurrentCalls = 2;
            o.MaxWaitingCalls = 2;
        });

        List<Task<RulesDecision>> calls = [.. Enumerable.Range(0, 4).Select(_ => client.DecideAsync(Request()))];
        await Polling.Until(() => handler.Calls == 2 && client.Waiting == 2, "two calls running and two waiting");

        Task<RulesDecision> oneMore = client.DecideAsync(Request());
        Assert.True(oneMore.IsCompleted, "A call over MaxWaitingCalls did not fail at once.");
        RulesServiceException busy = await Assert.ThrowsAsync<RulesServiceException>(() => oneMore);
        Assert.Equal("The rules service of room type 'chess' has 2 calls waiting already (RulesOptions.MaxWaitingCalls).", busy.Message);

        release.SetResult();
        foreach (RulesDecision decision in await Task.WhenAll(calls).WaitAsync(s_wait))
        {
            decision.Dispose();
        }

        Assert.Equal(4, handler.Calls);
        Assert.Equal(2, most);
        Assert.Equal(0, client.Waiting);
    }

    [Fact]
    public async Task An_answer_over_the_bound_with_a_content_length_fails_before_it_is_read()
    {
        CountingStream body = new(endless: false, length: 5000);
        Handler handler = new((_, _) =>
        {
            StreamContent content = new(body);
            content.Headers.ContentLength = 5000;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        });
        using RulesClient client = Client(handler, o => o.MaxDecisionBytes = 1000);

        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
        Assert.Equal("The rules service of room type 'chess' sent an answer of 5000 bytes, over MaxDecisionBytes (1000).", failure.Message);
        Assert.Equal(0, body.BytesRead);
        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task An_endless_answer_with_no_content_length_is_read_only_to_the_bound()
    {
        CountingStream body = new(endless: true);
        Handler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }));
        using RulesClient client = Client(handler, o => o.MaxDecisionBytes = 100_000);

        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
        Assert.Equal("The rules service of room type 'chess' sent an answer over that size, with no Content-Length, over MaxDecisionBytes (100000).", failure.Message);
        Assert.InRange(body.BytesRead, 100_001, 100_001);
        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task An_answer_exactly_at_the_bound_is_read()
    {
        string json = "{\"state\":\"" + new string('x', 1000 - 12) + "\"}";
        Assert.Equal(1000, json.Length);
        Handler handler = new((_, _) =>
        {
            // No Content-Length: the bound is found by reading.
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(json))) };
            return Task.FromResult(response);
        });
        using RulesClient client = Client(handler, o => o.MaxDecisionBytes = 1000);

        using RulesDecision decision = await client.DecideAsync(Request());
        Assert.Equal(990, decision.State.GetRawText().Length);
    }

    [Fact]
    public async Task An_error_status_reads_at_most_a_kilobyte_of_the_body_for_the_message()
    {
        CountingStream body = new(endless: true);
        Handler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StreamContent(body) }));
        using RulesClient client = Client(handler);

        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
        Assert.StartsWith("The rules service of room type 'chess' answered 500 Internal Server Error: xxxx", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1024, failure.Message.Count(c => c == 'x'));
        Assert.Equal(1024, body.BytesRead);
    }

    [Fact]
    public async Task A_service_that_cannot_be_reached_fails_with_the_cause_inside()
    {
        Handler handler = new((_, _) => throw new HttpRequestException("Connection refused (rules.test:80)"));
        using RulesClient client = Client(handler);

        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
        Assert.Equal("The rules service of room type 'chess' could not be reached at http://rules.test/decide: Connection refused (rules.test:80)", failure.Message);
        Assert.IsType<HttpRequestException>(failure.InnerException);
    }

    [Fact]
    public async Task The_callers_own_cancellation_is_not_turned_into_a_timeout()
    {
        Handler handler = new(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Ok();
        });
        using RulesClient client = Client(handler);
        using CancellationTokenSource cancel = new(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DecideAsync(Request(), cancel.Token)).WaitAsync(s_wait);
    }

    [Fact]
    public async Task A_request_buffer_goes_back_to_the_pool_after_a_call_but_not_while_a_write_of_it_is_still_running()
    {
        RecordingPool pool = new();

        // An ordinary call: the request buffer is the first array rented, and it goes back.
        using (RulesClient client = Client(new Handler((_, _) => Task.FromResult(Ok())), pool: pool))
        {
            (await client.DecideAsync(Request())).Dispose();
            byte[] request = pool.Rented[0];
            Assert.Contains(request, pool.Returned);
        }

        // A handler that starts writing the body, does not wait for the write, and gives up at the timeout: the write
        // is still running when the call is over.
        RecordingPool timedOut = new();
        BlockingStream sink = new();
        Task? copy = null;
        Handler slow = new(async (request, cancellationToken) =>
        {
            copy = request.Content!.CopyToAsync(sink, CancellationToken.None);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Ok();
        }, record: false);
        using (RulesClient client = Client(slow, o => o.Timeout = TimeSpan.FromMilliseconds(200), timedOut))
        {
            await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request())).WaitAsync(s_wait);
            byte[] request = timedOut.Rented[0];
            Assert.True(sink.Started.Task.IsCompleted, "The write never started.");
            Assert.DoesNotContain(request, timedOut.Returned);

            // When the write ends, the buffer is left to the garbage collector, never put back.
            sink.Release.SetResult();
            await copy!.WaitAsync(s_wait);
            Assert.DoesNotContain(request, timedOut.Returned);
            Assert.StartsWith("""{"version":1""", Encoding.UTF8.GetString(sink.Written.ToArray()), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_write_that_would_start_after_the_call_is_over_fails_instead_of_reading_a_returned_buffer()
    {
        RecordingPool pool = new();
        byte[] buffer = pool.Rent(16);
        "{}"u8.CopyTo(buffer);
        PooledRequestContent content = new(pool, buffer, 0, 2);
        content.Release();
        Assert.Contains(buffer, pool.Returned);
        Assert.True(content.Returned);
        HttpRequestException late = await Assert.ThrowsAsync<HttpRequestException>(() => content.CopyToAsync(new MemoryStream()));
        Assert.IsType<ObjectDisposedException>(late.InnerException);
        content.Release();
        content.Dispose();
        Assert.Single(pool.Returned);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>A rules service played in the test; it records what each request carried.</summary>
    /// <param name="answer">The answer to a request.</param>
    /// <param name="record">False to leave the body unread, for a test that writes it itself.</param>
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer, bool record = true) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public List<byte[]> Bodies { get; } = [];

        public List<long?> Lengths { get; } = [];

        public List<IReadOnlyDictionary<string, string>> Headers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (record && request.Content is { } content)
            {
                byte[] body = await content.ReadAsByteArrayAsync(cancellationToken);
                lock (Bodies)
                {
                    Bodies.Add(body);
                    Lengths.Add(content.Headers.ContentLength);
                    Headers.Add(request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)));
                }
            }

            return await answer(request, cancellationToken);
        }
    }

    /// <summary>A body whose reads wait until they are cancelled.</summary>
    private sealed class StallingStream : Stream
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public bool Disposed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body of 'x' that counts what was read: endless, or of a given length.</summary>
    private sealed class CountingStream(bool endless, long length = 0) : Stream
    {
        private long _read;

        public long BytesRead => Interlocked.Read(ref _read);

        public bool Disposed { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = endless ? count : (int)Math.Min(count, length - _read);
            buffer.AsSpan(offset, n).Fill((byte)'x');
            Interlocked.Add(ref _read, n);
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = endless ? buffer.Length : (int)Math.Min(buffer.Length, length - _read);
            buffer.Span[..n].Fill((byte)'x');
            Interlocked.Add(ref _read, n);
            return ValueTask.FromResult(n);
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A destination whose writes wait until the test lets them finish, whatever is cancelled.</summary>
    private sealed class BlockingStream : Stream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MemoryStream Written { get; } = new();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task;
            Written.Write(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
