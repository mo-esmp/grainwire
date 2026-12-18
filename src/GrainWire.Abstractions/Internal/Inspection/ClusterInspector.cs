namespace GrainWire.Internal;

/// <summary>
/// Asks every silo of the cluster for its part of an answer and merges the parts (design 6.4), from a silo or from a host
/// that is only an Orleans client. Each silo is asked by itself and waited for at most <see cref="Limit"/>, counted from
/// when it was asked, so one that hangs or is gone costs the limit once and holds up no other. A silo an answer names
/// that this host did not know is asked as soon as that answer arrives. Every answer says which silos are missing from it.
/// Not a grain: it runs in a host's request, and keeps nothing between questions.
/// </summary>
/// <param name="silos">The silos this host knows, and their inspectors.</param>
internal sealed class ClusterInspector(IClusterSilos silos)
{
    /// <summary>How long a silo is waited for by default.</summary>
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long each silo is waited for, counted from when it was asked: 3 seconds by default, under the 5 seconds a
    /// silo's inspector has for its answer. A silo that has not answered by then is named in <see cref="MissingSilos.NoAnswer"/>.
    /// A silo first named by an answer is asked only when that answer arrives, and waited for the limit from then, so
    /// one question can take the limit once for each such step: in practice two, about 6 seconds with the default.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Set to zero or less.</exception>
    public TimeSpan Limit
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            field = value;
        }
    } = DefaultLimit;

    /// <summary>The clock of <see cref="Limit"/>; the system's by default.</summary>
    public TimeProvider Time
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            field = value;
        }
    } = TimeProvider.System;

    /// <summary>Every silo's overview, in the order of the silos' addresses.</summary>
    /// <param name="cancellationToken">Ends the question; it then throws, and stops waiting for every silo.</param>
    /// <returns>The overviews of the silos that answered, and the silos missing.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<ClusterOverview> OverviewAsync(CancellationToken cancellationToken)
    {
        Answers<SiloOverview> answers = await AskAsync(static inspector => inspector.Overview(), static _ => false, cancellationToken).ConfigureAwait(false);
        return new ClusterOverview(answers.Received, answers.Missing);
    }

    /// <summary>
    /// The rooms of every silo that match <paramref name="query"/>, merged in its order and cut to its limit, which is
    /// taken as 1 to <see cref="RoomOrder.MaxLimit"/>. A room that two silos list, for a moment after a failover, is
    /// listed once, as the silo where it became active later has it, and counted once.
    /// </summary>
    /// <param name="query">The filter, the order and the limit, which each silo also applies to its own rooms.</param>
    /// <param name="cancellationToken">Ends the question; it then throws, and stops waiting for every silo.</param>
    /// <returns>The best rooms, best first; how many matched on the silos that answered; and the silos missing.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<ClusterRooms> RoomsAsync(RoomQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        Answers<SiloRooms> answers = await AskAsync(inspector => inspector.Rooms(query), static _ => false, cancellationToken).ConfigureAwait(false);

        // At most MaxLimit rows of each silo that answered.
        Dictionary<(string Type, string Id), RoomRow> rooms = [];
        int matched = 0;
        foreach (SiloRooms answer in answers.Received)
        {
            matched += answer.Matched;
            foreach (RoomRow row in answer.Rooms)
            {
                if (rooms.TryGetValue((row.Type, row.Id), out RoomRow? other))
                {
                    matched--;
                    if (row.ActiveSince <= other.ActiveSince)
                    {
                        continue;
                    }
                }

                rooms[(row.Type, row.Id)] = row;
            }
        }

        // Ranked as each silo ranked them, by the rows' own values, not by Stuck: see RoomRow.Stuck.
        RoomRow[] merged =
        [
            .. rooms.Values
                .Select(row => (Rank: RoomOrder.Rank(row, query.Sort), Row: row))
                .OrderBy(static ranked => ranked.Rank)
                .Take(Math.Clamp(query.Limit, 1, RoomOrder.MaxLimit))
                .Select(static ranked => ranked.Row),
        ];
        return new ClusterRooms(merged, Math.Max(0, matched), answers.Missing);
    }

    /// <summary>
    /// Looks into one room on the silo that has it. The first silo that has it is the answer, without waiting for the
    /// others: for a moment after a failover two silos can have it, and either is the room as it was.
    /// </summary>
    /// <param name="type">The room type name.</param>
    /// <param name="id">The room's id.</param>
    /// <param name="cancellationToken">Ends the question; it then throws, and stops waiting for every silo.</param>
    /// <returns>
    /// The room and its silo; or, when no silo that answered has it, null for both. Then the room is not active when
    /// nothing is missing, and may be on a missing silo otherwise. When the room is found, the silos not heard from by
    /// then are not waited for and not named as missing.
    /// </returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<ClusterRoom> RoomAsync(string type, string id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(id);
        Answers<SiloRoom> answers = await AskAsync(inspector => inspector.Room(type, id), static answer => answer.Details is not null, cancellationToken)
            .ConfigureAwait(false);
        SiloRoom? found = answers.Received.FirstOrDefault(static answer => answer.Details is not null);
        return new ClusterRoom(found?.Details, found?.Silo, answers.Missing);
    }

    /// <summary>The latest problems of every silo, newest first, cut to <paramref name="limit"/>.</summary>
    /// <param name="type">Only the problems of this room type; null for all.</param>
    /// <param name="limit">The most to return, taken as 1 to <see cref="RoomOrder.MaxProblems"/>.</param>
    /// <param name="cancellationToken">Ends the question; it then throws, and stops waiting for every silo.</param>
    /// <returns>The problems; how many of those the silos that answered keep matched; and the silos missing.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<ClusterProblems> ProblemsAsync(string? type, int limit, CancellationToken cancellationToken)
    {
        Answers<SiloProblems> answers = await AskAsync(inspector => inspector.Problems(type, limit), static _ => false, cancellationToken).ConfigureAwait(false);
        RoomProblem[] merged =
        [
            .. answers.Received
                .SelectMany(static answer => answer.Problems)
                .OrderByDescending(static problem => problem.At)
                .Take(Math.Clamp(limit, 1, RoomOrder.MaxProblems)),
        ];
        return new ClusterProblems(merged, answers.Received.Sum(static answer => answer.Matched), answers.Missing);
    }

    /// <summary>
    /// Asks every silo with rooms and the inspector, those this host knows and those the answers name, each once, until
    /// all have answered or failed, or <paramref name="enough"/> says an answer is all that is needed. Then stops
    /// waiting for the rest.
    /// </summary>
    private async Task<Answers<T>> AskAsync<T>(Func<ISiloInspectorGrain, Task<T>> ask, Func<T, bool> enough, CancellationToken cancellationToken)
        where T : SiloAnswer
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Every set here holds at most one entry for each silo heard of in this question, so is bounded by the
        // cluster's silos: those the host knows and those the answers name.
        Dictionary<SiloAddress, Heard> heard = [];
        HashSet<SiloAddress> knownToAnswerers = [];
        List<Task<Reply<T>>> open = [];
        List<T> received = [];
        using CancellationTokenSource question = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            foreach (PeerSilo silo in silos.Known())
            {
                Consider(silo, mayAsk: true);
            }

            while (open.Count > 0)
            {
                Task<Reply<T>> next = await Task.WhenAny(open).ConfigureAwait(false);
                open.Remove(next);
                cancellationToken.ThrowIfCancellationRequested();

                // A reply never fails: a silo that does not answer is a reply without an answer.
                (SiloAddress silo, T? answer) = await next.ConfigureAwait(false);
                if (answer is null)
                {
                    heard[silo].Failed = true;
                    continue;
                }

                // An answer that is enough still notes what its silo knows of the others, which is what the missing
                // silos are made of; it asks none of them, since none would be waited for.
                received.Add(answer);
                knownToAnswerers.Add(silo);
                bool done = enough(answer);
                foreach (PeerSilo peer in answer.Peers)
                {
                    knownToAnswerers.Add(peer.Silo);
                    Consider(peer, mayAsk: !done);
                }

                if (done)
                {
                    break;
                }
            }
        }
        finally
        {
            // Each call still open stops waiting at once, and leaves its silo's call observed; none is left running.
            await question.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(open).ConfigureAwait(false);
        }

        // A host's own list can be a minute old: a silo it knows that no silo that answered knows is gone, not missing.
        bool Counts(SiloAddress silo) => received.Count == 0 || knownToAnswerers.Contains(silo);
        SiloAddress[] noAnswer = [.. heard.Where(silo => silo.Value.Failed && Counts(silo.Key)).Select(static silo => silo.Key).Order()];
        SiloAddress[] olderVersion =
        [
            .. heard.Where(silo => !silo.Value.Asked && silo.Value.HasRooms && !silo.Value.HasInspector && Counts(silo.Key))
                .Select(static silo => silo.Key)
                .Order(),
        ];
        received.Sort(static (x, y) => x.Silo.CompareTo(y.Silo));
        return new Answers<T>(received, new MissingSilos(noAnswer, olderVersion));

        // What a silo has is what any source says it has: a silo whose manifest another has not received yet is listed
        // there with nothing. A silo is asked once, as soon as it is known to have rooms and the inspector, unless the
        // question has its answer already.
        void Consider(PeerSilo silo, bool mayAsk)
        {
            if (silo.Silo.IsClient)
            {
                return;
            }

            if (!heard.TryGetValue(silo.Silo, out Heard? known))
            {
                known = new Heard();
                heard.Add(silo.Silo, known);
            }

            known.HasRooms |= silo.HasRooms;
            known.HasInspector |= silo.HasInspector;
            if (mayAsk && !known.Asked && known.HasRooms && known.HasInspector)
            {
                known.Asked = true;
                open.Add(AskOneAsync(silo.Silo, ask, question.Token));
            }
        }
    }

    /// <summary>
    /// Asks one silo and waits at most <see cref="Limit"/> from now. Never throws: a silo that throws, has not answered
    /// by the limit, or is not waited for any more once <paramref name="cancellationToken"/> is cancelled, gives a reply
    /// without an answer.
    /// </summary>
    private async Task<Reply<T>> AskOneAsync<T>(SiloAddress silo, Func<ISiloInspectorGrain, Task<T>> ask, CancellationToken cancellationToken)
        where T : SiloAnswer
    {
        Task<T> call;
        try
        {
            call = ask(silos.InspectorOf(silo));
        }
        catch (Exception)
        {
            // Whatever keeps a silo from being asked keeps it from answering.
            return new Reply<T>(silo, null);
        }

        try
        {
            return new Reply<T>(silo, await call.WaitAsync(Limit, Time, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception)
        {
            // The call can still end after it is no longer waited for; its exception is observed then.
            _ = call.ContinueWith(static done => _ = done.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new Reply<T>(silo, null);
        }
    }

    /// <summary>What one question has heard of a silo.</summary>
    private sealed class Heard
    {
        public bool HasRooms { get; set; }

        public bool HasInspector { get; set; }

        public bool Asked { get; set; }

        /// <summary>Asked, and gave no answer: it threw, or did not answer within the limit.</summary>
        public bool Failed { get; set; }
    }

    /// <summary>A silo's reply: its answer, or null when it gave none.</summary>
    private readonly record struct Reply<T>(SiloAddress Silo, T? Answer) where T : SiloAnswer;

    /// <summary>The answers of the silos that answered, in the order of their addresses, and the silos missing.</summary>
    private sealed record Answers<T>(IReadOnlyList<T> Received, MissingSilos Missing) where T : SiloAnswer;
}

/// <summary>
/// The silos an answer of the cluster lacks: its lists and counts are then of the other silos alone, and a room not
/// found may be on one of these. A silo that no silo that answered knows is gone, and is not named.
/// </summary>
/// <param name="NoAnswer">
/// The silos asked that threw or did not answer within <see cref="ClusterInspector.Limit"/>, in the order of their addresses.
/// </param>
/// <param name="OlderVersion">
/// The silos with rooms that run a version of GrainWire without the inspector, as during a rolling upgrade, and so
/// were not asked; in the order of their addresses.
/// </param>
internal sealed record MissingSilos(IReadOnlyList<SiloAddress> NoAnswer, IReadOnlyList<SiloAddress> OlderVersion)
{
    /// <summary>Whether any silo is missing, so that the answer is incomplete.</summary>
    public bool Any => NoAnswer.Count > 0 || OlderVersion.Count > 0;
}

/// <summary>The cluster's rooms at a glance.</summary>
/// <param name="Silos">The overview of each silo that answered, in the order of their addresses.</param>
/// <param name="Missing">The silos missing from it.</param>
internal sealed record ClusterOverview(IReadOnlyList<SiloOverview> Silos, MissingSilos Missing);

/// <summary>The list of the cluster's rooms.</summary>
/// <param name="Rooms">The best rooms, best first, at most as many as were asked for.</param>
/// <param name="Matched">
/// How many rooms matched on the silos that answered, of which <paramref name="Rooms"/> are the best. A room two silos
/// list is counted once only when both list it in their best; otherwise, for a moment after a failover, it is counted
/// twice, and the earlier activation is shown when the later one is not in its silo's best.
/// </param>
/// <param name="Missing">The silos missing from it.</param>
internal sealed record ClusterRooms(IReadOnlyList<RoomRow> Rooms, int Matched, MissingSilos Missing);

/// <summary>A look into one room of the cluster.</summary>
/// <param name="Details">
/// The room, or null when no silo that answered has it: it is not active, or, when <paramref name="Missing"/> names a
/// silo, it may be on that one.
/// </param>
/// <param name="Silo">The silo that has the room, or null with <paramref name="Details"/>.</param>
/// <param name="Missing">The silos that had not answered or run an older version, when they may have the room.</param>
internal sealed record ClusterRoom(RoomDetails? Details, SiloAddress? Silo, MissingSilos Missing);

/// <summary>The latest problems of the cluster.</summary>
/// <param name="Problems">The latest problems, newest first, at most as many as were asked for.</param>
/// <param name="Matched">How many of the problems the silos that answered keep matched.</param>
/// <param name="Missing">The silos missing from it.</param>
internal sealed record ClusterProblems(IReadOnlyList<RoomProblem> Problems, int Matched, MissingSilos Missing);
