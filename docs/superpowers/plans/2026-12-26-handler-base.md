# HandlerBase Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A base class in `Beryllium.API` with a virtual method per event type and DirXML-like functions that collect the write-back.

**Architecture:** `HandlerBase` implements `IDirectoryChangeHandler`. `HandleAsync` puts a new `SourceChanges` (internal: the event's entry, the records so far, a lock) in an instance `AsyncLocal`, calls the method for the change type, then closes it and returns its records. The protected functions pass their change to the current `SourceChanges`, which does the grouping.

**Tech Stack:** .NET 10, xUnit v3. No new packages.

**Spec:** [docs/superpowers/specs/2026-12-26-handler-base-design.md](../specs/2026-12-26-handler-base-design.md)

## Global Constraints

- Follow `CLAUDE.md`: explicit types, `this.`, braces always, block-scoped namespaces, one public type per file, CRLF without a final newline, XML comments that say why. No `Async` suffix on the event methods (spec).
- The change records are in `Beryllium.API/WriteBack/`; everything in the project has the namespace `Beryllium.API`, whatever its folder.
- `Beryllium.API` keeps no dependencies. No change to `Beryllium/*.cs`, `IDirectoryChangeHandler` or the records.
- Never run `dotnet format`; the user does. Do not commit: leave each task in the working tree until the user asks.
- No live-directory run without the user's approval for that run.

Build and unit tests (Git Bash; `$ART` is a folder outside the repo):

```
dotnet build Beryllium.slnx -nologo -v q --artifacts-path "$ART"
IntegrationTest__Enabled=false IntegrationTest__CleanupLeftovers=false "$ART/bin/Beryllium.Tests/debug/Beryllium.Tests.exe"
```

Add `-class Beryllium.Tests.HandlerBaseTests` for this class alone. In every task: add the signatures with empty bodies so the tests compile, see the tests fail on their assertions, implement, see them pass, then run all unit tests (0 failed, 0 build warnings).

## Review Focus

1. **An RDN or parent with an escaped comma** (`cn=Doe\, Jane,ou=users,o=org`) is moved or renamed. Expect `cn=Doe\, Jane` kept whole (Task 3).
2. **A task the handler started but did not await** writes after the event ended. Expect an exception there, and never a record in another event's response (Task 1).
3. **A handler catches the `ArgumentException` of one bad call and goes on.** Expect the records before and after it intact (Task 2).
4. **An attribute of a new entry is set twice.** Expect the second value to win, not both values (Task 3).
5. **A handler calls another `HandlerBase` handler for the same event.** Expect each to return its own records (Task 1).

---

### Task 1: Event methods and collected records

**Files:**
- Create: `Beryllium.API/HandlerBase.cs`, `Beryllium.API/WriteBack/SourceChanges.cs`
- Test: `Beryllium.Tests/HandlerBaseTests.cs`, `Beryllium.Tests/Doubles/ScriptedBaseHandler.cs`

**Interfaces:**
- Produces, in `public abstract class HandlerBase : IDirectoryChangeHandler`:
  - `public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)`
  - `protected virtual Task OnAdd|OnModify|OnDelete|OnModDn|OnPasswordChange|OnOther(DirectoryChangeEvent change, CancellationToken cancellationToken)`, returning `Task.CompletedTask`
  - `protected void WriteBackRecord(ChangeRecord record)`
- Produces `internal sealed class SourceChanges(string dn)`: `void Add(ChangeRecord record)` (never grouped), `HandlerResponse? Close()` (null without records; any call after it throws `InvalidOperationException`). Every member takes the same `Lock`.
- Produces the test double `ScriptedBaseHandler(Func<ScriptedBaseHandler, DirectoryChangeEvent, CancellationToken, Task> script) : HandlerBase`: every event method adds its name to `Called` (a thread-safe collection) and runs the script. It has a public `new` method for each protected function, passing its arguments on.

- [ ] **Step 1: Tests.** Helper `Change(DirectoryChangeType type, string dn = "cn=jane,ou=users,o=org")`.
  - `Each_change_type_calls_its_own_method` (theory: `Add`/`OnAdd`, `Modify`/`OnModify`, `Delete`/`OnDelete`, `ModDn`/`OnModDn`, `PasswordChange`/`OnPasswordChange`, `Other`/`OnOther`, `(DirectoryChangeType)99`/`OnOther`): `Assert.Equal([method], handler.Called)`
  - `A_handler_that_overrides_or_writes_nothing_returns_null`: a class without overrides and an empty script both give `Assert.Null(response)`
  - `Records_come_back_in_the_order_of_the_calls`: two `WriteBackRecord` calls; `Assert.Same` for each of `response.Records`
  - `An_exception_of_the_event_method_reaches_the_service`: the script writes a record, then throws a `TransientHandlerException`; `Assert.Same` with the caught one
  - `Events_handled_at_once_keep_their_records_apart`: two events on one instance, both held at a `TaskCompletionSource` after their first record and writing a second after it; each response has only records with its own DN
  - `Tasks_an_event_method_awaits_can_write_in_parallel`: 100 `Task.Run` in `Task.WhenAll`; 100 records
  - `A_write_outside_an_event_is_refused`: `Assert.Throws<InvalidOperationException>(() => handler.WriteBackRecord(record))` before any event
  - `A_write_after_the_event_ended_is_refused`: the script starts, without awaiting it, a task that waits for a signal and then writes; after `HandleAsync` returned and a second event is running, signal: the task throws `InvalidOperationException` and the second response lacks its record
  - `A_handler_called_by_another_keeps_its_own_records`: the outer script awaits `inner.HandleAsync(change, ct)` between two records of its own; inner response 1 record, outer 2
- [ ] **Step 2: See them fail** (stub: `HandleAsync` returns null, functions do nothing). Expected: assertion failures, except the null test.
- [ ] **Step 3: Implement.** The `AsyncLocal<SourceChanges?>` is an instance field. Set it inside the `async` `HandleAsync`, so the caller's context does not keep it. Call `Close()` in a `finally`, so writes after an exception are refused too. The two exceptions' messages say what to do: write within the event method, and await what it starts.
- [ ] **Step 4: See them pass**, then all unit tests.

### Task 2: Attribute functions

**Files:**
- Modify: `Beryllium.API/HandlerBase.cs`, `Beryllium.API/WriteBack/SourceChanges.cs`, `Beryllium.Tests/Doubles/ScriptedBaseHandler.cs`
- Test: `Beryllium.Tests/HandlerBaseTests.cs`

**Interfaces:**
- Consumes: `SourceChanges` of Task 1.
- Produces, all `protected void`, ending in `string? dn = null`:
  - `AddSourceAttributeValue`, `SetSourceAttributeValue`, `DeleteSourceAttributeValue` `(string attribute, string value, …)` and `(string attribute, byte[] value, …)`
  - `AddSourceAttribute`, `SetSourceAttribute` `(string attribute, IEnumerable<string> values, …)` and `(string attribute, IEnumerable<byte[]> values, …)`
  - `DeleteSourceAttribute(string attribute, …)`
- Produces `SourceChanges.Modify(AttributeModification modification, string? dn)`.

- [ ] **Step 1: Tests.** Compare modifications by kind, attribute and the values' bytes.
  - `Attribute_functions_give_the_modification_they_name` (one case per function and value type): `Add`, `Replace` or `Delete` with the given values; `DeleteSourceAttribute` and `SetSourceAttribute` with an empty list give `Replace` without values. Without `dn` the record's DN is the event's, with `dn` it is that one.
  - `Consecutive_changes_to_one_entry_are_one_modify`: three calls, the third with the event's DN in upper case; one `ModifyEntry`, three modifications in order
  - `A_change_to_another_entry_starts_a_new_record`: own, group, own; three records in order
  - `WriteBackRecord_is_not_grouped_with_the_calls_around_it`: set, `WriteBackRecord(ModifyEntry of the same DN)`, set; three records, the middle one `Assert.Same`
  - `A_refused_call_leaves_the_other_changes_alone`: a good call, then calls with the attribute `"a:b"`, a blank DN, `AddSourceAttribute` with an empty list and with a null value, each `Assert.ThrowsAny<ArgumentException>`, then a good call; one `ModifyEntry` with the two good modifications
- [ ] **Step 2: See them fail.** Expected: `response` is null.
- [ ] **Step 3: Implement.** Records are immutable, so grouping replaces the last record with a new `ModifyEntry` of the old modifications and the new one. A flag says whether the last record came from a function and may be added to. Compare DNs with `StringComparison.OrdinalIgnoreCase`.
- [ ] **Step 4: See them pass**, then all unit tests.

### Task 3: Object functions

**Files:**
- Create: `Beryllium.API/WriteBack/DnParts.cs`
- Modify: `Beryllium.API/HandlerBase.cs`, `Beryllium.API/WriteBack/SourceChanges.cs`, `Beryllium.Tests/Doubles/ScriptedBaseHandler.cs`
- Test: `Beryllium.Tests/HandlerBaseTests.cs`

**Interfaces:**
- Consumes: `SourceChanges.Modify` and the flag of Task 2.
- Produces, all `protected void`:
  - `AddSourceObject(string dn, string objectClass, params EntryAttribute[] attributes)`
  - `DeleteSourceObject(string? dn = null)`
  - `RenameSourceObject(string newRdn, string? dn = null)`, `MoveSourceObject(string newSuperior, string? dn = null)`
- Produces `internal static class DnParts`: `static (string Rdn, string? Parent) Split(string dn)`, at the first `,` not escaped by `\`, trimming unescaped spaces around both.

- [ ] **Step 1: Tests.**
  - `A_new_object_has_its_class_and_attributes`: one `AddEntry`; `objectClass` first, then the given attributes
  - `Attributes_added_straight_after_a_new_object_are_part_of_it`: `AddSourceObject("cn=new,o=org", "inetOrgPerson")`, then set `sn`, add `mail` twice, all with its DN; one `AddEntry` with `sn` and both `mail` values
  - `Setting_an_attribute_of_a_new_object_again_replaces_it`: `sn` set to `"a"`, then `"b"`; `AddEntry` with `sn` `"a"`, then `ModifyEntry` with `Replace sn "b"`
  - `Deleting_from_a_new_object_starts_a_modify`: a delete after the add gives `AddEntry`, `ModifyEntry`; an add of a value after that goes to the `ModifyEntry`, so the order holds
  - `Delete_rename_and_move_give_their_records` (with and without `dn`): `DeleteEntry`; `RenameEntry` with `DeleteOldRdn` true and no `NewSuperior`; for a move the same RDN with `NewSuperior`
  - `After_a_rename_or_move_the_entry_has_its_new_DN` (theory: event DN, action, expected DN of a following `SetSourceAttributeValue`):
    - `cn=jane,ou=users,o=org`, rename `cn=jd` → `cn=jd,ou=users,o=org`
    - `cn=Doe\, Jane,ou=users,o=org`, move `ou=x,o=org` → `cn=Doe\, Jane,ou=x,o=org`
    - `cn=a,ou=R\,D,o=org`, rename `cn=b` → `cn=b,ou=R\,D,o=org`
    - `o=org`, rename `o=new` → `o=new`
    - `cn=jane,ou=users,o=org`, rename to `cn=jd`, then move to `ou=x,o=org` → `cn=jd,ou=x,o=org`
  - `Renaming_another_entry_leaves_the_target_alone`: rename with `dn: "cn=other,o=org"`; the next call without `dn` has the event's DN. Naming the event's own DN explicitly does change it.
  - `A_refused_rename_leaves_the_entry_where_it_was`: `RenameSourceObject("jd")` throws `ArgumentException`; the next call has the old DN
- [ ] **Step 2: See them fail.** Expected: no such records.
- [ ] **Step 3: Implement.** An add of values joins the pending `AddEntry`; a set joins it only when it has values and the entry has no attribute of that name yet (ignoring case). Work out the new DN only after the `RenameEntry` was built, since its constructor checks the RDN.
- [ ] **Step 4: See them pass**, then all unit tests.

### Task 4: As a loaded handler, and documentation

**Files:**
- Create: `Beryllium.Tests.Plugin/BaseHandler.cs`
- Modify: `Beryllium.Tests/HandlerUnloadTests.cs`, `Beryllium/README.md`, `CLAUDE.md`, `docs/specs.md`, `Beryllium.API/IDirectoryChangeHandler.cs` (comment only)

**Interfaces:**
- Consumes: all functions above.
- Produces: `public sealed class BaseHandler : HandlerBase` in `Beryllium.Tests.Plugin`; `OnAdd` awaits `Task.Yield()` and calls `SetSourceAttributeValue("description", change.Dn)`.

- [ ] **Step 1: Test** in `HandlerUnloadTests`: `A_handler_derived_from_HandlerBase_writes_back_and_unloads`. Resolve the class from the `PluginCopy`, create and call it in a method that is not inlined and returns the `HandlerResponse` (its types are the service's); `Assert.Equal("cn=a,o=x", record.Dn)` for its one record, then unload, `Assert.False(unloading.IsLoaded)` and `Replace()` while the response is still referenced (`GC.KeepAlive`).
- [ ] **Step 2: See it fail** because the class is not in the assembly; add it; see it pass.
- [ ] **Step 3: Documentation.** README, *Handler assemblies*: a subsection `#### HandlerBase` with an example, the event table, the function table and the rules of the spec; one sentence in *Write-back* that points to it. `CLAUDE.md`: `HandlerBase` in the `Beryllium.API/` line. `docs/specs.md`, section 8: one Given/when/then line for collected changes. The interface's comment names the base class.
- [ ] **Step 4: Check.** Debug and Release builds without warnings, all unit tests in both, `git diff --check` clean, no change under `Beryllium/` but the README.

Afterwards, only with the user's approval for the run: a live test in `WriteBackIntegrationTests` that a `Replace` without values succeeds for an attribute the entry lacks. If eDirectory refuses it, the spec's `DeleteSourceAttribute` rule goes back to the user.
