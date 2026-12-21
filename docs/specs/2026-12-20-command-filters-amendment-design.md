# A step around every command: amendment to the GrainWire design

Date: 2026-12-20
Status: built in the pull request for issue [#50](https://github.com/mo-esmp/grainwire/issues/50). The plan, with
the decisions and their reasons, is [2026-12-20-command-filters.md](../plans/2026-12-20-command-filters.md).
Amends: sections 7.8 (command pipeline) and 7.12 (server API) of
[the GrainWire design](2026-11-15-grainwire-design.md).

## 1. What changes

A room developer can write once what has to happen for every command of a room: an audit entry, a limit for each
player, a trace, a check. There are two forms of the same step. A room overrides `AroundCommand`, which has the
room's state. A silo registers an `IRoomCommandFilter` for one room type or for all of them
(`AddCommandFilter<TFilter>()`), which has none and is one instance for the silo. Both receive a `CommandContext`
(the command's room, name, sender, member, data and id) and a `next` that runs the rest.

No wire format changes, and neither do the gateway, the clients or the guarantees.

## 2. The GrainWire design

- **7.8, command pipeline.** Step 4 becomes: *run the step around the command, which runs the handler.* The
  registered filters run in the order they were added, then the room's own `AroundCommand`, then the handler (or
  `OnCommand`). All of it runs where the handler alone ran: after validation (step 1) and de-duplication (step 2),
  inside the state copy of step 3 and the outbox scope of step 4. So:
  - a command the room refuses in step 1, and a retry answered in step 2, reach no filter;
  - `Reject` from the step is the handler's `Reject` of step 5, and any other exception is the handler's
    exception;
  - what the step sends is queued in the same outbox and released in step 6, only after the commit;
  - the step adds no interleaving: it is awaited in the room's turn. That also holds for a step that does not
    wait for the `next` it called (it returns, or rejects, while the handler still runs): the step decides the
    outcome, but step 5 does not begin until every filter, the room's `AroundCommand` and the handler that were
    started have ended. What they change and send until then is part of this command. The room logs a warning.

  The step is told how the handler ended, not whether the commit of step 5 succeeded.

  Step 3's rule for `Rollback = None` gets one more exception, beside the payload that could not be read. A
  rejection is trusted to have changed nothing when the room's own code made it, the handler or `AroundCommand`,
  also when a filter replaces it with its own. A rejection is not trusted when the step makes it after the
  room's own code has run: after the handler or `AroundCommand` returned (with or without the handler having
  been called), or in place of another exception of theirs. A persistent room then reloads from storage; an
  in-memory room keeps what was changed and logs a warning.

  A room type with no filter, whose class does not override `AroundCommand`, runs step 4 as before: the pipeline
  reads a few fields to find that out, allocates nothing for it, and its closure and state machines are the size
  they were. A room activation holds one reference more.

  The step wraps commands only: a member's and one from server code (`ServerCommand`, `PostServerCommand`). The
  framework operations of 7.10, the hooks of 7.12, deadlines, `ExecuteAsync` and the user channel's notices are
  not commands and do not go through it.

- **7.12, server API.** Hooks: add `AroundCommand(command, next)`. New public types: `IRoomCommandFilter`
  (`InvokeAsync(command, next)`) and `CommandContext` (`Room`, `Name`, `Sender`, `Member`, `Data`, `CommandId`,
  `HasHandler`, `Broadcast`, `SendTo`, `Reject`). Setup: `AddCommandFilter<TFilter>()` and
  `AddCommandFilter<TFilter>(roomType)` on the silo builder. The filters of a room type are resolved as singletons
  and chained once, when the room type's options are built; the silo builds those at startup, so a filter that
  cannot be created stops it there.

## 3. What it is not

Orleans' grain call filters (`IIncomingGrainCallFilter`) stay what they were: a step around the call to the grain,
before the pipeline of 7.8 and outside the room's operation. The plan says why the step is not built on them.
