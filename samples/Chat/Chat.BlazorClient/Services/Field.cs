using System.Text.Json;
using ChatSample.BlazorClient.Chat;
using Microsoft.JSInterop;

namespace ChatSample.BlazorClient.Services;

/// <summary>A member of the open chat as the field shows them.</summary>
/// <param name="Name">The username.</param>
/// <param name="Colour">The user's colour (see <see cref="Palette"/>).</param>
/// <param name="State"><c>here</c> with the chat open, <c>lost</c> while their connection is away, <c>out</c> otherwise.</param>
public sealed record FieldPerson(string Name, string Colour, string State);

/// <summary>A message as the field shows it: a ring in its sender's colour, wider for a longer text.</summary>
public sealed record FieldMessage(long Id, string Colour, int Length);

/// <summary>The open chat as the field shows it.</summary>
public sealed record FieldRoom(string Id, string Me, IReadOnlyList<FieldPerson> People, IReadOnlyList<FieldMessage> Messages);

/// <summary>A chat of the user's list as the field shows it.</summary>
public sealed record FieldChat(string Id, string Title, int Unread);

/// <summary>
/// The picture behind the pages (<c>wwwroot/js/field.js</c>): each chat is a circle of light, and each message goes
/// through it. It only shows what the pages tell it, and it is decoration: when it cannot run, the chat works without it.
/// </summary>
public sealed class Field(IJSRuntime js)
{
    private Task<IJSObjectReference?>? _module;
    private string _chats = "";
    private string _room = "";
    private bool _away;

    /// <summary>Starts drawing. Call it once, when the canvas is on the page.</summary>
    public Task StartAsync() => CallAsync("start");

    /// <summary>Shows a circle for each chat in the list.</summary>
    public Task ShowChatsAsync(IReadOnlyList<ChatSummary> chats)
    {
        List<FieldChat> shown = [.. chats.Take(12).Select(chat => new FieldChat(chat.Id, chat.Title, chat.Unread))];
        string text = JsonSerializer.Serialize(shown);
        if (text == _chats)
        {
            return Task.CompletedTask;
        }

        _chats = text;
        return CallAsync("showChats", shown);
    }

    /// <summary>Shows the open chat with its members and messages, or no open chat.</summary>
    public Task ShowRoomAsync(FieldRoom? room)
    {
        // The page is drawn again for each letter that the user types, so what has not changed is not sent again.
        string text = JsonSerializer.Serialize(room);
        if (text == _room)
        {
            return Task.CompletedTask;
        }

        _room = text;
        return CallAsync("showRoom", room);
    }

    /// <summary>Lets a message run from its sender through the chat's room.</summary>
    public Task HearAsync(string chatId, string sender) => CallAsync("hear", chatId, sender);

    /// <summary>Takes the colours away while there is no connection, and brings them back.</summary>
    public Task ShowAwayAsync(bool away)
    {
        if (away == _away)
        {
            return Task.CompletedTask;
        }

        _away = away;
        return CallAsync("showAway", away);
    }

    private async Task CallAsync(string name, params object?[] args)
    {
        try
        {
            if (await (_module ??= LoadAsync()) is { } module)
            {
                await module.InvokeVoidAsync(name, args);
            }
        }
        catch (JSException)
        {
            // The picture is a nicety: it must never take the chat down.
        }
    }

    private async Task<IJSObjectReference?> LoadAsync()
    {
        try
        {
            return await js.InvokeAsync<IJSObjectReference>("import", "./js/field.js");
        }
        catch (JSException)
        {
            return null;
        }
    }
}
