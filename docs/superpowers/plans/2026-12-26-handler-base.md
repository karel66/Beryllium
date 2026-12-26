# HandlerBase Implementation Plan (second version)

Later the same day `HandlerBase` moved to a project of its own as `Beryllium.Drivers.NullDriverBase`; this document keeps the old name.

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `HandlerBase` gives its event methods a `SourceChanges` to write back with, instead of functions on the handler and an `AsyncLocal`.

**Architecture:** An internal `RecordList` holds one event's records, lock and closed flag. `SourceEntry` (an existing entry), `SourceChanges : SourceEntry` (the event's entry, and the way to the others) and `NewSourceEntry` (an entry being created) share it. `HandlerBase` only dispatches and closes.

**Tech Stack:** .NET 10, xUnit v3. No new packages.

**Spec:** [docs/superpowers/specs/2026-12-26-handler-base-design.md](../specs/2026-12-26-handler-base-design.md)

**Before:** commit `383e0e5` has the first version, which this replaces.

## Global Constraints

- Follow `CLAUDE.md`: explicit types, `this.`, braces always, block-scoped namespaces, one public type per file, CRLF without a final newline, XML comments that say why.
- Everything in `Beryllium.API` has the namespace `Beryllium.API`, whatever its folder. No change to `Beryllium/*.cs` or the records.
- Never run `dotnet format`; the user does. Do not commit until the user asks. No live-directory run without approval for that run.

## Review Focus

1. **`SetAttribute` with an empty array** (a source without values). Expect an exception, never a removed attribute (Task 1).
2. **A new entry gets an attribute after other records were added.** Expect it in the `AddEntry`, still in its first place (Task 1).
3. **An event method throws while a task it did not await still writes.** Expect the task to get an exception (Task 2).
4. **The event's entry is moved, then `Entry(old DN)` is asked for.** Expect another entry, not the event's (Task 1).
5. **A handler that implements the interface itself returns `Close()`.** Expect the records, or null without any (Task 1).

---

### Task 1: The source objects

**Files:** create `Beryllium.API/WriteBack/RecordList.cs`, `SourceEntry.cs`, `NewSourceEntry.cs` and `Beryllium.Tests/SourceChangesTests.cs`; rewrite `Beryllium.API/WriteBack/SourceChanges.cs`; add `Require.AtLeastOne<T>(IEnumerable<T>? values, string name)`.

**Produces:** the public members in the spec's tables, with values as `params IEnumerable<string>` and `params IEnumerable<byte[]>`.

- [ ] Tests for every row of the tables and every rule of the spec, and lines 1, 2, 4 and 5 above
- [ ] See them fail against stubs; implement; see them pass

### Task 2: HandlerBase

**Files:** rewrite `Beryllium.API/HandlerBase.cs`, `Beryllium.Tests/HandlerBaseTests.cs`, `Beryllium.Tests/Doubles/ScriptedBaseHandler.cs`, `Beryllium.Tests.Plugin/BaseHandler.cs`.

**Produces:** `protected virtual Task OnX(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)` for the six event methods.

- [ ] Tests: dispatch, null without records, exception unchanged, parallel events apart, line 3 above; the unload test stays
- [ ] See them fail against stubs; implement; see them pass

### Task 3: Documentation and checks

- [ ] README (*HandlerBase*, *Write-back*), `CLAUDE.md`, the comment of `IDirectoryChangeHandler`
- [ ] Debug and Release without warnings, all unit tests in both, `git diff --check`; then one fresh review
