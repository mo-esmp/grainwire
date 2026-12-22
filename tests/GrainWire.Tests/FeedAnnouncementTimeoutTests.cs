using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FeedSample.Server.Feeds;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests;

/// <summary>
/// The feed sample's announcements endpoint when the room does not answer in time. It runs on its own host, with
/// room commands that time out, since a real room answers too fast to time out.
/// </summary>
public sealed class FeedAnnouncementTimeoutTests : IAsyncLifetime
{
    private readonly int _port = Ports.Next();
    private readonly TimingOutRoomCommands _rooms = new();
    private WebApplication? _app;

    public async Task InitializeAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{_port}");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IRoomCommands>(_rooms);
        _app = builder.Build();
        _app.MapAnnouncements();
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private async Task<(HttpStatusCode Status, string? Code, string? Detail)> AnnounceAsync(string? key)
    {
        using HttpClient http = new() { BaseAddress = new Uri($"http://127.0.0.1:{_port}") };
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/feeds/releases/announcements")
        {
            Content = JsonContent.Create(new { author = "ci-bot", text = "Build 41 passed" }),
        };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        using HttpResponseMessage response = await http.SendAsync(request);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.GetProperty("code").GetString(), doc.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_timeout_of_a_call_with_a_key_says_to_send_it_again_with_the_same_key()
    {
        (HttpStatusCode status, string? code, string? detail) = await AnnounceAsync("build-41");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("outcome-unknown", code);
        Assert.Contains("Send it again with the same Idempotency-Key", detail, StringComparison.Ordinal);
        Assert.Equal("announce:build-41", _rooms.CommandIds.Single());
    }

    [Fact]
    public async Task A_timeout_of_a_call_without_a_key_says_to_check_the_feed_before_sending_it_again()
    {
        (HttpStatusCode status, string? code, string? detail) = await AnnounceAsync(key: null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("outcome-unknown", code);
        Assert.Contains("Check the feed before you send it again", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("same Idempotency-Key", detail, StringComparison.Ordinal);
        Assert.Null(_rooms.CommandIds.Single());
    }

    /// <summary>Room commands whose every call times out, as Orleans reports a call that got no answer in time.</summary>
    private sealed class TimingOutRoomCommands : IRoomCommands
    {
        public List<string?> CommandIds { get; } = [];

        public Task<RoomCommandResult> SendAsync(
            RoomAddress room, string name, object? data = null, string? commandId = null, string? incarnation = null,
            CancellationToken cancellationToken = default)
        {
            CommandIds.Add(commandId);
            return Task.FromException<RoomCommandResult>(new TimeoutException("No answer in time."));
        }

        public void Post(RoomAddress room, string name, object? data = null) => throw new NotSupportedException();

        public Task<UserNoticeOutcome> SendToUserAsync(
            PlayerId player, string name, object? data = null, bool keep = false, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void PostToUser(PlayerId player, string name, object? data = null, bool keep = false) => throw new NotSupportedException();
    }
}
