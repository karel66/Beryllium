# Typed Handler Response Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** `IDirectoryChangeHandler.HandleAsync` returns a typed `HandlerResponse` of change records defined in `Beryllium.API`, and the service applies those records directly; LDIF goes away.

**Architecture:** New record types in `Beryllium.API` replace the service's internal `LdifRecord` model. `PluginFilterHandler` passes `response.Records` to `WriteBack.ApplyAsync`, which applies them exactly as before. `LdifParser` and its tests are deleted.

**Tech Stack:** .NET 10, C#, xUnit v3 (Microsoft.Testing.Platform), Novell.Directory.Ldap.NETStandard.

**Spec:** `docs/superpowers/specs/2026-12-19-typed-handler-response-design.md`

## Global Constraints

- Style per `CLAUDE.md`/`.editorconfig`. New files: block-scoped namespaces, `this.`, explicit types, braces always, CRLF, no final newline. Don't reformat old files that use file-scoped namespaces and `var`.
- Edit files with CRLF-preserving tools; never `sed -i`.
- `Beryllium.API` keeps no dependencies beyond the BCL (no `Beryllium.Ldap.DN`).
- Record values are never logged by the service. `ChangeRecord.ToString()` is the record's LDIF, values included, so service logs name a record by number, DN and change type only, never through `ToString()` or by passing the record object as a log argument.
- Metrics label `change_type` keeps `add`, `delete`, `modify`, `modrdn`. Refusal reason `invalid-ldif` disappears; `no-password` stays.
- No commits: the user commits when they ask.
- Unit test command (VS locks the normal test exe):
  `OUT="C:/Users/karel/AppData/Local/Temp/claude/s/766217464757/scratchpad/testbin"; dotnet build Beryllium.Tests -nologo -v q -o "$OUT"` then `IntegrationTest__Enabled=false IntegrationTest__CleanupLeftovers=false "$OUT/Beryllium.Tests.exe"`.
- Live tests write to the lab directory and need the user's approval for each run; always `IntegrationTest__CleanupLeftovers=false`.

## Review Focus

1. **Values in logs:** `ToString()` now holds values (a record setting a password carries it), so a record object passed to a logger would leak them. `WriteBack` logs through `Describe(number, record)` only. Test in `WriteBackTests`: `Write_back_logs_name_records_without_values`: a recording logger collects every line across a run where one record is refused, and no line contains the values `Engineer` or `jane.doe` (the RDN value appears in the DN, so use the title value and a member DN that isn't otherwise logged).
2. **The handler changes its list after returning:** `HandlerResponse` copies the records, and each record copies its lists, so later changes by the handler don't change what is applied. Test: `The_response_copies_the_records`.
3. **A record constructor throws in the handler:** an `ArgumentException` from `ModifyEntry` is a non-transient handler error: logged, metrics outcome `failed`, nothing written, event not retried. Test in `WriteBackTests`: `A_handler_building_a_bad_record_writes_nothing`.
4. **An empty response:** `null`, `HandlerResponse.None` and `new HandlerResponse()` open no connection and refuse nothing. Theory: `A_response_without_records_needs_no_connection`.
5. **Rename under a root entry:** `RenameEntry` of a DN with no parent and no `NewSuperior` gives the new DN as the RDN alone, as `LdifRecord.NewDn` did; the "already applied" check depends on it. Test in `WriteBackTests`: `The_new_dn_of_a_rename_follows_the_parent`.

---

### Task 1: The response types in Beryllium.API

**Files:**
- Create: `Beryllium.API/HandlerResponse.cs`
- Test: `Beryllium.Tests/HandlerResponseTests.cs`

**Interfaces:**
- Produces (namespace `Beryllium.API`):
  - `public sealed class HandlerResponse` with `HandlerResponse(params ChangeRecord[] records)`, `HandlerResponse(IEnumerable<ChangeRecord> records)`, `IReadOnlyList<ChangeRecord> Records`, `static HandlerResponse None`. A null record throws `ArgumentException`.
  - `public abstract record ChangeRecord(string Dn)`, which throws `ArgumentException` on null/whitespace `Dn`, has `public abstract string ChangeType { get; }` (`"add"`, `"delete"`, `"modify"`, `"modrdn"`), and declares `public sealed override string ToString()`, returning the record as LDIF (RFC 2849): `dn:`, `changetype:`, then
    - add: one `name: value` line per value;
    - modify: `add:|delete:|replace: attr`, its value lines, then `-`;
    - modrdn: `newrdn:`, `deleteoldrdn: 1|0`, and `newsuperior:` when set.

    Lines end with `\n`, nothing is folded, and there is no trailing blank line. A DN or value that is not an RFC 2849 SAFE-STRING (any byte above 0x7F, NUL, CR or LF; starting with space, `:` or `<`; ending with space; empty is safe) is written as `name:: base64`. Derived types call a protected abstract `WriteBody(StringBuilder)`.
  - `public sealed record AddEntry(string Dn, IReadOnlyList<EntryAttribute> Attributes)`, needing at least one attribute (copied).
  - `public sealed record DeleteEntry(string Dn)`.
  - `public sealed record ModifyEntry(string Dn, IReadOnlyList<AttributeModification> Modifications)`, needing at least one modification (copied).
  - `public sealed record RenameEntry(string Dn, string NewRdn, bool DeleteOldRdn = true, string? NewSuperior = null)`. `NewRdn` must not be blank; `NewSuperior` may be null but not blank.
  - `public sealed record EntryAttribute(string Name, IReadOnlyList<byte[]> Values)` plus `EntryAttribute(string name, params string[] values)` (UTF-8). It needs a non-blank name and at least one value; values are copied and a null value throws.
  - `public enum ModificationKind { Add, Delete, Replace }`.
  - `public sealed record AttributeModification(ModificationKind Kind, string Attribute, IReadOnlyList<byte[]> Values)`, with a non-blank attribute and at least one value for `Add`. It has static `Add`, `Delete` and `Replace(string attribute, params string[] values)` (UTF-8) and `(string attribute, params byte[][] values)` overloads.
  - Lists given to the records are copied into arrays, so `ModifyEntry` with a `List<>` the handler changes afterwards keeps the old contents.

- [ ] **Step 1: Write the failing tests** in `HandlerResponseTests` (namespace `Beryllium.Tests`):
  - `String_values_are_utf8`: `new EntryAttribute("description", "jürgen ✓").Values[0]` equals `Encoding.UTF8.GetBytes("jürgen ✓")`; the same holds for `AttributeModification.Replace("description", "jürgen ✓")`.
  - `Records_without_what_they_need_are_refused` (Theory): `Assert.Throws<ArgumentException>` for `new DeleteEntry(" ")`, `new AddEntry("cn=x", [])`, `new ModifyEntry("cn=x", [])`, `new RenameEntry("cn=x", "")`, `new RenameEntry("cn=x", "cn=y", NewSuperior: " ")`, `new EntryAttribute("cn")`, `AttributeModification.Add("mail")`, `new HandlerResponse(new DeleteEntry("cn=x"), null!)`.
  - `Delete_and_replace_need_no_values`: `AttributeModification.Delete("mail").Values` and `AttributeModification.Replace("mail").Values` are empty.
  - `The_response_copies_the_records`: build `List<ChangeRecord> list = [new DeleteEntry("cn=a")]`, create the response, `list.Add(new DeleteEntry("cn=b"))`; `Records` still has one. The same holds for a `ModifyEntry` built from a `List<AttributeModification>`.
  - `A_record_prints_as_ldif` (Theory over the four types), with exact expected text, e.g. for a modify: `"dn: cn=x,o=org\nchangetype: modify\nreplace: title\ntitle: Engineer\n-\nadd: mail\nmail: x@o\n-\ndelete: fax\n-"`, and for a rename with a new superior: `"dn: cn=x,o=org\nchangetype: modrdn\nnewrdn: cn=y\ndeleteoldrdn: 1\nnewsuperior: ou=a,o=org"`.
  - `Unsafe_values_are_base64` (Theory): `"jürgen ✓"`, `" lead"`, `"trail "`, `":x"`, `"<x"`, `"a\nb"` print as `description:: ` + base64 of the UTF-8 bytes; `"plain"` prints as `description: plain`; a non-ASCII DN prints as `dn:: `.
  - `Ldif_text_round_trips_through_the_old_parser`: before Task 2 deletes `LdifParser`, check that the text of each record type (including base64 values) parses with `LdifParser.Parse` to the same DN, change type and values. Task 2 deletes this test together with the parser.
  - `None_has_no_records`: `HandlerResponse.None.Records` is empty.
- [ ] **Step 2: Run the unit tests and make sure they fail** (build error: types not defined).
- [ ] **Step 3: Implement the types** in `Beryllium.API/HandlerResponse.cs`. Add XML docs that say why:
  - values are bytes so binary attributes work;
  - `Replace` with no values removes the attribute;
  - checks happen in the handler, so nothing is half-applied;
  - DN syntax is left to eDirectory.

  Validation goes in the positional records' property initializers (`public string Dn { get; } = Check(Dn);`) or in explicit constructors, whichever reads cleaner.
- [ ] **Step 4: Run the unit tests and make sure they pass** (all, including the existing 314).

### Task 2: Switch the contract and the service to the records

**Files:**
- Modify: `Beryllium.API/IDirectoryChangeHandler.cs`, `Beryllium/Handlers/PluginFilterHandler.cs`, `Beryllium/Handlers/WriteBack.cs`, `Beryllium/Diagnostics/BerylliumMetrics.cs` (doc of `refused`: only `no-password`)
- Delete: `Beryllium/Ldap/LdifParser.cs`, `Beryllium.Tests/LdifParserTests.cs`
- Modify (tests): `Beryllium.Tests/TestPlugin.cs`, `Beryllium.Tests.Plugin/EchoHandler.cs`, `Beryllium.Tests/GroupMembershipResponder.cs`, `Beryllium.Tests/GroupMembershipResponderTests.cs`, `Beryllium.Tests/PluginFilterHandlerTests.cs`, `Beryllium.Tests/WriteBackTests.cs`, `Beryllium.Tests/Integration/WriteBackIntegrationTests.cs`, `Beryllium.Tests/Integration/GroupMembershipIntegrationTests.cs`

**Interfaces:**
- Consumes: Task 1's types.
- Produces:
  - `Task<HandlerResponse?> IDirectoryChangeHandler.HandleAsync(DirectoryChangeEvent, CancellationToken)`.
  - `WriteBack.ApplyAsync(MonitoredSearch filter, DirectoryChangeEvent change, IReadOnlyList<ChangeRecord> records, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken)`.
  - `internal static string? WriteBack.NewDn(RenameEntry rename)`: `NewSuperior ?? DN.Parent(Dn)`, then RDN alone when the parent is empty (the old `LdifRecord.NewDn` logic).
  - `internal static string WriteBack.Describe(int number, ChangeRecord record)` → `"record {number} ({record.Dn}, {record.ChangeType})"`, number 1-based; never `{record}`, which is LDIF with values.
  - `ScriptedHandler` steps are `Func<DirectoryChangeEvent, CancellationToken, Task<HandlerResponse?>>`; `Returns(HandlerResponse? response = null)`.
  - `GroupMembershipResponder.Response(DirectoryChangeEvent)` returns `HandlerResponse?` (replaces `Script`); its `Responses` list replaces `Scripts`.
  - `EchoHandler`: when the filter's `Reply` setting is set, it returns `new HandlerResponse(new ModifyEntry(change.Dn, [AttributeModification.Replace("description", reply)]))`, with `{dn}` replaced in `reply`; otherwise it returns null.

- [ ] **Step 1: Update the tests to the new contract first.**
  - `WriteBackTests`: replace the `Script` const with a `static readonly HandlerResponse Response` holding the same three records (a modify that replaces title with Engineer; an add of `cn=staff,ou=groups,o=org` with objectClass and member; a rename to `cn=jane.doe` with deleteOldRdn). `ScriptApplied` stays as it is.
    - `A_script_without_records_needs_no_connection` becomes `A_response_without_records_needs_no_connection`, a theory over `null`, `HandlerResponse.None` and `new HandlerResponse()`.
    - `A_script_with_one_bad_record_has_none_applied` becomes `A_handler_building_a_bad_record_writes_nothing`. The handler step throws what `new ModifyEntry(Jane, [])` throws. Assert no writes, no connects, `beryllium.handler.duration` outcome `failed`, and `Refused` = 0.
    - Add `Write_back_logs_name_records_without_values` (see Review Focus 1): `Create` takes an optional logger, and the `add` is refused via `this._directory.Script`.
    - Add `The_new_dn_of_a_rename_follows_the_parent` (Theory): `("cn=jane,ou=users,o=org", null)` → `"cn=jane.doe,ou=users,o=org"`, `("cn=jane,ou=users,o=org", "ou=staff,o=org")` → `"cn=jane.doe,ou=staff,o=org"`, `("o=org", null)` → `"cn=jane.doe"`.
  - `PluginFilterHandlerTests`:
    - `A_script_without_a_writer_account_is_refused` returns `new HandlerResponse(new DeleteEntry("cn=x,o=org"))`;
    - `A_handler_with_nothing_to_write_writes_nothing` becomes a theory over `null` and `HandlerResponse.None`;
    - the inner handler at line ~357 returns `Task.FromResult<HandlerResponse?>(null)`;
    - `The_service_builds_the_handler_of_the_filters_assembly` asserts the returned record is a `ModifyEntry` with DN `cn=jane,ou=users,o=org`, whose single modification is `Replace` of `description` with UTF-8 `"# for cn=jane,ou=users,o=org"`.
  - `GroupMembershipResponderTests`: assert on `Response(...)` records (`ModifyEntry` per group, with `Add`/`Delete` of `member` = the user's DN) instead of parsing LDIF.
  - `Integration/WriteBackIntegrationTests`:
    - the queue holds `HandlerResponse` objects that build the same records. Drop the fold check: assert the two telephone numbers as given, `["+372 555 0100", "+372 555 0101"]`. Keep the UTF-8 value `"jürgen ✓"` as a string value.
    - The "does not parse" step goes.
    - The log assertion becomes `l.Contains("record 2 (cn=missing,", ...)`, and the record counts stay 8 applied and 1 failed.
  - `Integration/GroupMembershipIntegrationTests`: `responder.Responses`, and check each response's records rather than script text.
- [ ] **Step 2: Build and make sure it fails** (the contract still returns `string?`).
- [ ] **Step 3: Switch the code.**
  - `IDirectoryChangeHandler`: change the return type. The doc says: null or a response with no records writes nothing, and a record constructor that throws counts like any other exception.
  - `PluginFilterHandler`:
    - `script` becomes `HandlerResponse? response`;
    - `WriteBackAsync` returns when `response is null || response.Records.Count == 0`, keeps the `no-password` refusal, and calls `ApplyAsync` with `response.Records`;
    - delete the parse step, the BOM trim and the `invalid-ldif` branch;
    - `Refuse`'s message reads "returned records for … that are not applied".
  - `WriteBack`:
    - use `ChangeRecord` with a type switch (`AddEntry`, `DeleteEntry`, `ModifyEntry`, `RenameEntry`) in `ApplyAsync(connection, record, again, ct)` and `AlreadyAppliedAsync`;
    - `Name(record)` becomes `record.ChangeType`;
    - log records through `Describe(next + 1, records[next])`, never by passing the record object to the logger;
    - rename uses `NewDn`;
    - update the class doc ("the records a handler returned", "record's number, DN and change type").
  - Delete `LdifParser.cs` and `LdifParserTests.cs`.
  - Update `TestPlugin`, `EchoHandler` and `GroupMembershipResponder` to the produced interfaces above.
- [ ] **Step 4: Build, run the format check on the changed files, run the unit tests**: everything passes, and the count changes only by removed and added tests.

### Task 3: Docs

**Files:**
- Modify: `Beryllium/README.md`, `CLAUDE.md`

- [ ] **Step 1: README.**
  - The handler example returns `Task<HandlerResponse?>`, with a comment "return the changes for Beryllium to write back, or null".
  - The **Result** bullet describes records.
  - In *Write-back*, the LDIF example becomes a C# example building a `HandlerResponse`: a `ModifyEntry` that replaces title and adds mail, and a `RenameEntry`.
  - The **Script** bullet becomes **Records**: the four types, values as bytes or UTF-8 strings, and `Replace` or `Delete` with no values.
  - **Nothing to apply** becomes null, `None` or no records.
  - **All or nothing up front** now covers the constructor checks in the handler plus the `WriterAccount` password, and errors name "record 3 (dn, modify)".
  - **Refused by eDirectory** says "number, DN, change type".
  - The metrics table: `refused` reason `no-password` only.
  - Say that a record's `ToString()` is its LDIF, values included, so handlers should not log records that may carry secrets.
  - Under "What was verified", drop the LDIF-fold sentence but keep the facts about eDirectory.
- [ ] **Step 2: CLAUDE.md.**
  - The intro says "the records a handler returns are written back".
  - Remove `LdifParser` from the `Ldap/` list.
  - `WriteBack` "applies the records a handler returns".
  - The `Beryllium.API` bullet lists `HandlerResponse` and the record types.
  - The invariant reads: "Write-back records are applied only from the response the filter's handler returns, and only as `WriterAccount`… Values from the records are never logged."
- [ ] **Step 3: Check that nothing in the repo still mentions LDIF** (`grep -rni "ldif" --include=*.cs --include=*.md . | grep -v docs/superpowers | grep -v /bin/ | grep -v /obj/`); only deliberate mentions should remain.

### Task 4: Verify

- [ ] **Step 1:** Build, run the format check on all changed files (only the existing CA1873 infos are allowed) and run the unit tests. Expected: no failures.
- [ ] **Step 2:** Ask the user before the live run, then run `IntegrationTest__CleanupLeftovers=false "$OUT/Beryllium.Tests.exe" -namespace Beryllium.Tests.Integration`. Expected: 7 passed, 1 skipped.