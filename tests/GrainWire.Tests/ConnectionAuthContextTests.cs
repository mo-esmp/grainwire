using GrainWire.Server;
using Microsoft.AspNetCore.Http;

namespace GrainWire.Tests;

/// <summary>The HTTP context an authenticator is given can be read only while the gateway offers it.</summary>
public sealed class ConnectionAuthContextTests
{
    [Fact]
    public void A_context_created_with_the_requests_http_context_returns_it()
    {
        DefaultHttpContext http = new();
        ConnectionAuthContext context = new() { ClientId = "c1", HttpContext = http };

        Assert.Same(http, context.HttpContext);
    }

    [Fact]
    public void A_context_created_without_an_http_context_throws_when_it_is_read()
    {
        ConnectionAuthContext context = new() { ClientId = "c1" };

        Assert.Throws<InvalidOperationException>(() => context.HttpContext);
    }

    [Fact]
    public void The_http_context_cannot_be_read_once_it_has_been_taken_away()
    {
        ConnectionAuthContext context = new() { ClientId = "c1", HttpContext = new DefaultHttpContext() };

        context.ReleaseHttpContext();
        context.ReleaseHttpContext();

        Assert.Throws<InvalidOperationException>(() => context.HttpContext);
    }

    [Fact]
    public void The_http_context_cannot_be_read_once_the_call_is_cancelled()
    {
        using CancellationTokenSource cancellation = new();
        DefaultHttpContext http = new();
        ConnectionAuthContext context = new() { ClientId = "c1", HttpContext = http, Cancellation = cancellation.Token };
        Assert.Same(http, context.HttpContext);

        cancellation.Cancel();

        Assert.Throws<InvalidOperationException>(() => context.HttpContext);
    }

    [Fact]
    public void A_null_http_context_is_refused()
    {
        // The null is the point of the test: a caller without nullable checks can pass one.
        Assert.Throws<ArgumentNullException>(() => new ConnectionAuthContext { ClientId = "c1", HttpContext = null! });
    }
}
