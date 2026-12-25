# An overview for the dashboard: amendment to the metrics and live view design

Date: 2026-12-25
Status: built; the owner asked for it on 2026-12-25: closer to the Orleans dashboard, in the style of GrainWire's
website, with fewer effects.
Amends: sections 3 (non-goals), 5.4 (what it costs), 6.1 (a summary of each active room), 6.8 (the HTTP API) and 6.9 (the page) of
[Metrics and the live room view](2026-12-16-metrics-and-live-view-design.md).

## 1. What changes

The page opened with a list of rooms under one line of totals. That finds a room that is stuck, and says little about how
the cluster is doing. The page now opens with an overview: tiles, two charts, the commands that stand out, the room types,
the silos and the latest problems. The rooms, one room and the problems keep what they show and get the same look.

The rooms had no count by command, so the silos now keep one.

No wire format changes, and neither do the gateway, the clients, the guarantees or who may open the dashboard.

## 2. The metrics and live view design

- **3, non-goals.** *Graphs over time* is one no longer, in part: the page draws the last 5 minutes, from what it has seen
  itself. Anything longer, and alerts, stay with Grafana and its like, from the metrics. The other non-goals stand.
- **5.4, what it costs.** A command's time is now read whether or not anybody listens to `room.command.duration`: two
  reads of the monotonic clock and three interlocked additions for each command (four for one that was refused or
  failed). A save is still timed only for a listener. The rest of the section stands: nothing is kept in a local of an
  async method, and a command allocates the same as before, which `MetricsAllocationTests` checks.
- **6.1, the summary.** Beside its totals, each silo counts by room type and command: runs, refusals, failures and time.
  - The first room of a type makes the counters, one for each command the class declares and one for every other name
    (`_OTHER`), so clients cannot make them grow. All rooms of the type share them, and a room finds its counter in a
    frozen dictionary, without a lock.
  - What is counted is what `room.command.duration` measures: commands that ran. One refused before its operation
    started is in the silo's total of commands and in no command's count.
  - The counts never go down while the silo runs, like the other totals.
- **6.8, the HTTP API.** Each silo in `api/v1/overview` also has `byCommand`: `type`, `name`, `count`, `rejections`,
  `failures` and `milliseconds`. That adds to version 1 and changes nothing in it. A silo on a version without the counts
  sends an empty list, and a host on such a version ignores them.
- **6.9, the page.**
  - There are four places. The overview is at `#/`, where the list of rooms was; the list is at `#/rooms`, as its
    links already were.
  - **The history is kept by the page alone**, for 5 minutes, and starts when the page is opened. A silo that kept one
    would spend memory while nobody looks, and a host that kept one would have to ask while nobody looks.
  - **Two charts, not one with two scales**: commands a second with the failed ones, and the average time.
  - The charts are read with the pointer or the arrow keys, and a table has the same numbers.
  - **It is dark only**, where the design had light and dark: it follows the website, which is dark.
  - The page's files are still plain modules without a build step, and the content security policy is unchanged. So the
    page uses the system's fonts, not the website's.

## 3. Approaches considered

| Approach | Why it was not chosen |
|---|---|
| The page works out its lists from the metrics | A meter gives nothing until somebody listens, and a listener in the silo for the page's sake would turn on every histogram |
| Count only while a dashboard asks | The first answers would be wrong, and a silo would have to know who is looking |
| A chart library or a framework for the page | A build step and a dependency for two line charts |
| One chart with commands, failures and time, as the Orleans dashboard has | Two scales in one chart suggest a relation between the lines that depends on how the scales were chosen |

## 4. What was measured

`bench/GrainWire.Bench`, `run --rooms 1000 --members 200 --seconds 15 --runs 3`, .NET 10.0.16 with the default collector,
everything on one machine with 4 logical cores. `main` (bcf908d) and this change took turns, two sets each. The figures are
the medians of the three runs of a set, first set and second set.

| Figure | `main` | This change |
|---|---|---|
| 1,000 small rooms, 200 commands/s: request to reply, p50 | 0.9, 1.1 ms | 1.1, 1.0 ms |
| p99 | 5.8, 7.3 ms | 7.3, 7.1 ms |
| Silo CPU in 15 s | 4.1, 4.4 s | 4.7, 4.5 s |
| Silo, bytes allocated in 15 s | 128.9, 128.9 MB | 128.9, 129.0 MB |
| Room of 200 members, 5 events/s: request to reply, p50 | 3.5, 4.1 ms | 4.1, 3.8 ms |
| p99 | 19.9, 13.3 ms | 16.4, 15.4 ms |
| Silo CPU in 15 s | 0.6, 0.7 s | 0.7, 0.6 s |

The bytes are the same. The difference in time is as large between the two sets of `main` as between `main` and this change,
except for the CPU of the small rooms, where both sets of this change are above both of `main`: by 0.1 to 0.6 s, or 2 to
15%, with single runs that overlap. The counting cannot be the cause of that. Timed by itself in a loop on the same
machine, it takes about 65 ns for a command, clock reads included, and 220 to 250 ns when four threads add to one counter
without a pause: under a millisecond for the 3,000 commands of a run. The runs are short and were not made on a quiet
machine: files were edited while they ran.
