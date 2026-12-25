# Pause and resume of handlers: design

**Intent.** An administrator replaces handler assemblies, and changes their settings, without stopping the service. eDirectory cannot replay events, so every service stop loses the changes made meanwhile; a pause loses none.

**Decided with the user (2026-12-25).** Two commands, `Beryllium.exe --pause` and `Beryllium.exe --resume`. A resume applies the handler settings only: `HandlerAssembly`, `HandlerClass` and the handler's own keys. Every other setting still needs a restart.

## Approaches

| Option | Trade-off |
|---|---|
| **A. Pause at the handler (picked)** | Only the handler is swapped. The stream, the queues and the workers keep running, so the delivery guarantees are not touched. |
| B. Stop and rebuild each filter's queue and workers | Could also add and remove filters, but needs `PersistPendingEvents` and reworks the restore order. |
| C. Load handlers from a copy of their folder | Files are never locked, but a swap step is still needed, and the copies must be protected like the originals. |

## Pause

1. No handler gets a new call. Calls under way, retry waits and write-backs are cancelled, as at a service stop, and have 10 seconds to end.
2. Each handler is disposed, and the assemblies are unloaded. The command waits up to 5 seconds for .NET to let go of them.
3. The command lists each assembly as unloaded (its files can be replaced) or still loaded. A handler that ignores cancellation, or leaves a timer, thread or static event behind, stays loaded; the way out is to publish the new version to another folder and change `HandlerAssembly`.

A handler whose call has not ended is disposed when the call ends. Its event is not handed to the new handler before that.

A second `--pause` changes nothing and reports the assemblies again.

## While paused

- Events are received, matched, saved and queued as usual, in order.
- The event a call was cancelled for is handed over again after the resume, with `Replayed` true and the same `DeliveryId`. If the records of its write-back were saved, the write-back goes on where it was and the handler is not called again.
- The log has a warning when the pause starts, and the gauge `beryllium.handlers.paused` is 1.
- The pause is not remembered: a restart loads the handlers of the current settings.

A handler that answers the cancellation with an exception of its own gets the event again too. Until now such an event was dropped, also at a service stop; this changes for both.

## Resume

1. All settings sources are read again and checked in full, as at startup.
2. Filters are matched by `Name`. A filter that runs but is no longer in the settings refuses the resume.
3. The new handler classes are checked against the running service too: a `WriterAccount` password added to the file is not in use until a restart.
4. If anything is wrong, or a handler's constructor throws, the command lists the problems, what was loaded is unloaded again, and the service stays paused.
5. Otherwise all filters get their new handlers together, and delivery goes on with the interrupted events, then the queued ones.
6. Other settings that differ from those the service started with are named (never their values), with a note that they need a restart. They do not refuse the resume.

A `--resume` when not paused is refused.

## The command channel

- A named pipe, `Beryllium-<hash of the pending-events folder>`, so two services on one computer do not answer for each other. The commands find it from the settings, like `--pending`.
- Only SYSTEM, Administrators and the account the service runs as can open it. A name taken by another process is logged, and the service runs without the commands.
- The commands take no arguments. Exit code 0: done. 1: paused, but something is still loaded. 2: refused, not running, or no access.

## Two causes of a locked file, found beforehand

- The service's container keeps an `ILogger<T>` it created for good, and with it the handler's assembly (tested 2026-12-25). The logger is made with `ILoggerFactory` instead; tested the same day, the assembly then unloads and its file can be deleted.
- The host watches `appsettings.json` and re-runs the settings check when it changes, which loads the handler assemblies. The watch is turned off; the README already says that changes need a restart.

## Left out

Pausing one filter, remembering the pause across a restart, reloading by itself when a file changes, and changing filters at a resume.
