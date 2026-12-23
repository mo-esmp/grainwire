using ChatSample.BlazorClient.Services;
using GrainWire.Client;

namespace ChatSample.BlazorClient.Chat;

/// <summary>
/// The user's chat list, kept up to date. It listens to the user's channel, loads the list from the API and applies
/// the notices that follow: a new message moves its chat to the top and counts as unread, and a chat that was added
/// or removed reloads the list. There is one for the whole app.
/// </summary>
public sealed class Inbox(ChatConnection connection, ChatApi api, Session session)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1); // one start or stop at a time
    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<InboxEvent> _pending = [];
    private IReadOnlyList<ChatSummary> _chats = [];
    private string? _listOwner; // the user the list belongs to
    private int _loads; // loads in progress; events that arrive during one are applied to its result
    private long _loadsStarted; // numbers each load in the order it was asked for
    private long _loadApplied; // the number of the load whose list is shown; older ones are dropped
    private int _generation; // changes on every start and stop, so a stale start or close can tell

    /// <summary>Called whenever the list or the error changes. It can be called on any thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// Called for each new message in any of the user's chats, their own too, with the chat's id and the message. It
    /// can be called on any thread.
    /// </summary>
    public event Action<string, MessageDto>? Arrived;

    /// <summary>The user's chats, the one with the newest message first.</summary>
    public IReadOnlyList<ChatSummary> Chats
    {
        get
        {
            lock (_gate)
            {
                return _chats;
            }
        }
    }

    /// <summary>True while <see cref="StartAsync"/> is running.</summary>
    public bool IsStarting { get; private set; }

    /// <summary>Why the list could not be loaded, or null.</summary>
    public string? Error { get; private set; }

    /// <summary>
    /// The chat the user has open. Its new messages do not count as unread, because the user sees them.
    /// </summary>
    public string? OpenChatId { get; set; }

    /// <summary>
    /// Listens to the user's channel, then loads the chat list. The handlers come first, so that nothing that happens
    /// while the list is loading is missed. Calling it again starts over.
    /// </summary>
    public async Task StartAsync()
    {
        // Starts and stops run one after the other, so that an older stop never takes away the handlers of a newer start.
        await _lifecycle.WaitAsync();
        try
        {
            IsStarting = true;
            Changed?.Invoke();
            await StartCoreAsync();
        }
        finally
        {
            IsStarting = false;
            _lifecycle.Release();
            Changed?.Invoke();
        }
    }

    private async Task StartCoreAsync()
    {
        string? me = session.Username;
        if (me is null)
        {
            return;
        }

        int generation = await StopCoreAsync();
        bool cleared = false;
        lock (_gate)
        {
            if (_listOwner != me)
            {
                // Another user than the one the list was loaded for: never show their chats.
                _chats = [];
                _pending.Clear();
                _listOwner = me;
                cleared = true;
            }
        }

        if (cleared)
        {
            Changed?.Invoke();
        }

        try
        {
            GrainWireClient client = await connection.GetAsync();

            // The channel is the client's, for as long as it is connected: nothing to join or leave. The client joined
            // it as part of connecting, and joins it again after every reconnect.
            UserChannel channel = client.User ?? throw new InvalidOperationException("The chat server does not offer user channels.");
            lock (_gate)
            {
                if (generation != _generation)
                {
                    // Stopped, or started again, while the connection was opened.
                    return;
                }

                // The channel catches up after it is joined and after every reconnect, and notices may have been missed
                // before that, so the list is loaded again each time.
                _subscriptions.Add(channel.OnSnapshot(info => { _ = ReloadAsync(); }));
                _subscriptions.Add(channel.On<InboxEvent>("activity", OnActivity));
                _subscriptions.Add(channel.On<InboxEvent>("added", added => { _ = ReloadAsync(); }));
                _subscriptions.Add(channel.On<InboxEvent>("removed", removed => { _ = ReloadAsync(); }));
            }
        }
        catch (Exception error) when (error is GrainWireClientException or ArgumentException or InvalidOperationException)
        {
            Fail(error);
            return;
        }

        await ReloadAsync();
    }

    /// <summary>Stops listening to the user's channel and forgets the list. Call it when the user signs out.</summary>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            await StopCoreAsync();

            // Cleared before the lifecycle lock is released, so a start queued behind this stop never has its list
            // wiped by it.
            lock (_gate)
            {
                _chats = [];
                _pending.Clear();
                _listOwner = null;
            }

            Error = null;
        }
        finally
        {
            _lifecycle.Release();
        }

        Changed?.Invoke();
    }

    /// <summary>The user has read the chat, so its unread count goes to zero.</summary>
    public void MarkReadLocally(string chatId)
    {
        lock (_gate)
        {
            int index = _chats.ToList().FindIndex(chat => chat.Id == chatId);
            if (index < 0 || _chats[index].Unread == 0)
            {
                return;
            }

            List<ChatSummary> chats = [.. _chats];
            chats[index] = chats[index] with { Unread = 0 };
            _chats = chats;
        }

        Changed?.Invoke();
    }

    private Task<int> StopCoreAsync()
    {
        lock (_gate)
        {
            foreach (IDisposable subscription in _subscriptions)
            {
                subscription.Dispose();
            }

            _subscriptions.Clear();
            return Task.FromResult(++_generation);
        }
    }

    private void OnActivity(InboxEvent activity)
    {
        if (activity.Message is { } message)
        {
            Arrived?.Invoke(activity.ChatId, message);
        }

        bool known;
        lock (_gate)
        {
            if (_loads > 0)
            {
                // A load is under way and its result may or may not include this message: apply it to the result.
                _pending.Add(activity);
            }

            known = TryApplyActivityLocked(activity);
        }

        if (!known)
        {
            // A chat this list has not seen yet.
            _ = ReloadAsync();
            return;
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Moves the chat to the top with its new message. Returns false when the list has no such chat.
    /// A message the list already shows is not counted twice.
    /// </summary>
    private bool TryApplyActivityLocked(InboxEvent activity)
    {
        if (activity.Message is not { } message)
        {
            return true;
        }

        int index = _chats.ToList().FindIndex(chat => chat.Id == activity.ChatId);
        if (index < 0)
        {
            return false;
        }

        ChatSummary chat = _chats[index];
        if (chat.LastMessage is { } last && last.Id >= message.Id)
        {
            return true;
        }

        bool unread = message.Sender != session.Username && activity.ChatId != OpenChatId;
        ChatSummary updated = chat with { LastMessage = message, Unread = chat.Unread + (unread ? 1 : 0) };
        List<ChatSummary> chats = [.. _chats];
        chats.RemoveAt(index);
        chats.Insert(0, updated);
        _chats = chats;
        return true;
    }

    private async Task ReloadAsync()
    {
        int generation;
        long version;
        lock (_gate)
        {
            _loads++;
            generation = _generation;
            version = ++_loadsStarted;
        }

        try
        {
            IReadOnlyList<ChatSummary> loaded = await api.ListChatsAsync();
            lock (_gate)
            {
                // Stopped or started again meanwhile (this list may belong to the user before), or a load that was
                // asked for later has already been applied: either way this list is out of date.
                if (generation != _generation || version < _loadApplied)
                {
                    return;
                }

                // The loaded list replaces the old one. Events that came in while it loaded are applied on top;
                // those it already includes are skipped.
                _loadApplied = version;
                _chats = loaded;
                foreach (InboxEvent activity in _pending)
                {
                    TryApplyActivityLocked(activity);
                }

                Error = null;
            }
        }
        catch (ApiException error)
        {
            lock (_gate)
            {
                // An out-of-date load that failed says nothing about the list shown now.
                if (generation == _generation && version > _loadApplied)
                {
                    Error = error.Message;
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (--_loads == 0)
                {
                    _pending.Clear();
                }
            }
        }

        Changed?.Invoke();
    }

    private void Fail(Exception error)
    {
        Error = error switch
        {
            NotConnectedException => "You are offline. Reconnecting…",
            ConnectException => "The chat server cannot be reached. Is it running?",
            _ => string.IsNullOrEmpty(error.Message) ? "The chat list could not be opened." : error.Message,
        };
        Changed?.Invoke();
    }
}
