# ID Generator Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Handlers can take `IIdGenerator` in their constructor and get the next ID of a policy object in eDirectory, never the same one twice.

**Architecture:** `IdPolicy` holds the arithmetic (parse, next number, format) and knows nothing of LDAP operations. `IdGenerator` reads a policy and swaps its last ID in one modify, over the existing `LdapConnectionPool` as `WriterAccount`. It reaches handlers the way `IDirectoryReader` does.

**Tech Stack:** .NET 10, Novell.Directory.Ldap.NETStandard, xUnit v3. No new packages.

**Spec:** [docs/superpowers/specs/2026-12-24-id-generator-design.md](../specs/2026-12-24-id-generator-design.md)

> **Later change (2026-12-24):** the attributes are now `beryl-idPol*`, defined in `schema/id-policy-schema.ldif`. The names below are as the plan was carried out.

## Global Constraints

- Follow `CLAUDE.md`: explicit types, `this.`, braces always, block-scoped namespaces, sealed classes, one public type per file, CRLF without a final newline, XML comments that say why.
- Never run `dotnet format`; the user does. Do not commit: leave each task in the working tree until the user asks.
- Anything that runs against the live directory needs the user's approval for that run. Test objects go only in a `LiveContainer`. Always set `IntegrationTest__CleanupLeftovers=false`.
- Never log an issued ID. Never print passwords or `cms:` values.
- `Beryllium.API` gets no dependency on the service or the LDAP library.

Build and unit tests (Git Bash; `$ART` is a folder outside the repo):

```
dotnet build Beryllium.slnx -nologo -v q --artifacts-path "$ART"
IntegrationTest__Enabled=false IntegrationTest__CleanupLeftovers=false "$ART/bin/Beryllium.Tests/debug/Beryllium.Tests.exe"
```

Add `-class Beryllium.Tests.<Class>` to run one class.

## Review Focus

1. **The account may read the policy but not its last ID.** It looks like a new policy; starting at the minimum would repeat IDs. Expect an error, nothing issued (Task 3).
2. **The answer to the modify is lost.** Expect the next number, never the lost one again (Task 3).
3. **An administrator raises the minimum, or lowers the maximum below the last ID.** Expect the new minimum, or "used up" (Task 2).
4. **A policy name that comes from data**, such as `x,ou=other`. Expect a refusal, not a read elsewhere (Task 3).
5. **A malformed exclude list** (`10-`, `9-3`, `a`). Expect an error naming the policy, not a list that is ignored (Task 2).

---

### Task 1: Check NetIQ's format in the lab (read only)

**Files:** none kept. Results go in the spec, and in Task 5 in the README.

**Interfaces:**
- Produces: the LDAP name of the policy class and its required attributes, for Task 5; confirmation of the attribute names and formats Tasks 2 and 3 use.

- [ ] **Step 1: Ask the user** for approval to read the lab's schema and any existing ID policies. Nothing is written.
- [ ] **Step 2: Read** with a throwaway test outside the repo's tracked files, using `LiveDirectory.ServiceOptions` and `LdapConnectionFactory.CreateBoundConnectionAsync`:
  - the `objectClasses` and `attributeTypes` values of `cn=schema` that contain `DirXML-idPol`, or are named by such a class;
  - every entry that has `DirXML-idPolMin`, with its DN, `objectClass` and `DirXML-idPol*` attributes.
- [ ] **Step 3: Compare with the spec** and correct the spec where it differs:
  - the attributes exist under these names and are single-valued;
  - the policy is named by `cn`;
  - `DirXML-idPolLastID` is the bare number, without the prefix;
  - if an entry with an ID issued under Fill exists, its number has as many digits as the maximum.
- [ ] **Step 4: Stop and ask the user if the schema is not there.** The choice is then theirs: install NetIQ's schema, or give Beryllium its own. Tasks 2 to 4 need only the attribute names.
- [ ] **Step 5: Delete the throwaway test.**
- [ ] **Step 6 (added after the check):** `schema/id-policy-schema.ldif` with the class `berylliumIdPolicy`, and `schema/id-policy-example.ldif` with `o=Beryllium` and a policy. The user applies them.

---

### Task 2: The contract and the numbers

**Files:**
- Create: `Beryllium.API/IIdGenerator.cs`, `Beryllium.API/IdPolicyException.cs`, `Beryllium/Handlers/IdPolicy.cs`
- Test: `Beryllium.Tests/IdPolicyTests.cs`

**Interfaces:**
- Produces, in `Beryllium.API`:
  - `public interface IIdGenerator { Task<string> NextIdAsync(string policy, CancellationToken cancellationToken = default); }`
  - `public sealed class IdPolicyException(string message, Exception? innerException = null) : Exception(message, innerException)`
- Produces, in `Beryllium.Handlers`, `internal sealed class IdPolicy`:
  - constants `LastIdAttribute`, `MinAttribute`, `MaxAttribute`, `PrefixAttribute`, `FillAttribute`, `AreaAttribute`, `AreaIncludesAttribute` with the names in the spec, and `static readonly string[] Attributes` holding all seven
  - `static IdPolicy Read(string name, LdapEntry entry)`, which throws `IdPolicyException`
  - `string? LastId { get; }`: exactly as stored, since the modify must delete that value
  - `long? Next()`: null when the range is used up
  - `string Format(long id)`

- [ ] **Step 1: Write the failing tests.** The helper builds an `LdapEntry` for `cn=wfid,ou=ids,o=org` from the arguments that are not null.

```csharp
private static IdPolicy Policy(string? last = null, string? min = "100", string? max = "2000", string? prefix = null,
    string? fill = null, string? area = null, string? include = null)

[Theory]
[InlineData(null, 100L)]    // none issued yet
[InlineData("100", 101L)]
[InlineData("0150", 151L)]
[InlineData("50", 100L)]    // the minimum was raised
[InlineData("1999", 2000L)]
[InlineData("2000", null)]
[InlineData("5000", null)]  // the maximum was lowered
public void The_next_number_follows_the_last_one_within_the_range(string? last, long? next) => Assert.Equal(next, Policy(last).Next());

[Theory]
[InlineData("100", "101,102,110-120", null, 103L)]
[InlineData("109", "110-120,121", null, 122L)]
[InlineData("109", "115-130, 110-120", "FALSE", 131L)] // not sorted, overlapping
[InlineData("1999", "2000", null, null)]
[InlineData(null, "300-310,200", "TRUE", 200L)]
[InlineData("200", "300-310,200", "TRUE", 300L)]
[InlineData("310", "300-310,200", "TRUE", null)]
[InlineData("100", " ", "TRUE", 101L)]                 // a blank list restricts nothing
public void The_list_leaves_numbers_out_or_names_the_only_ones(string? last, string area, string? include, long? next) =>
    Assert.Equal(next, Policy(last, area: area, include: include).Next());

[Fact]
public void The_number_is_filled_to_the_digits_of_the_maximum_and_follows_the_prefix()
{
    Assert.Equal("WFID0101", Policy(prefix: "WFID", fill: "TRUE").Format(101));
    Assert.Equal("WFID101", Policy(prefix: "WFID", fill: "FALSE").Format(101));
    Assert.Equal("101", Policy().Format(101));
}

[Theory]
[InlineData(null, null, "2000", null)]
[InlineData(null, "100", null, null)]
[InlineData(null, "abc", "2000", null)]
[InlineData(null, "-1", "2000", null)]
[InlineData(null, "3000", "2000", null)]
[InlineData("x1", "100", "2000", null)]
[InlineData(null, "100", "2000", "10-")]
[InlineData(null, "100", "2000", "9-3")]
[InlineData(null, "100", "2000", "a")]
public void A_policy_with_unusable_values_is_refused_by_name(string? last, string? min, string? max, string? area) =>
    Assert.Contains("wfid", Assert.Throws<IdPolicyException>(() => Policy(last, min, max, area: area)).Message);
```

- [ ] **Step 2: Build.** Expected: errors, `IdPolicy` and `IdPolicyException` do not exist.
- [ ] **Step 3: Implement the three files.**
  - Parse numbers as `long`, digits only (`NumberStyles.None`, invariant culture). A message names the policy and the attribute; for a missing minimum or maximum it adds that the WriterAccount may have no right to read it.
  - `Next()` starts at `max(minimum, last + 1)`, or the minimum when nothing was issued. Sort the ranges by their start and go through them once, never number by number (a range may span two billion). Leaving out: a range that holds the candidate moves it to the range's end plus one. Only these: the first range that ends at or after the candidate gives `max(candidate, start)`. Over the maximum gives null.
  - The comments on `IIdGenerator` tell a handler's author that gaps are normal, that a change handed over again gets a new ID, so check first whether the entry has one, and which errors to let go.
- [ ] **Step 4: Run** `-class Beryllium.Tests.IdPolicyTests`. Expected: all pass.

---

### Task 3: Issue IDs from the directory

**Files:**
- Create: `Beryllium/Options/IdPolicyOptions.cs`, `Beryllium/Handlers/IdGenerator.cs`
- Modify: `Beryllium/Options/BerylliumOptions.cs`, `Beryllium/Ldap/LdapErrors.cs`, `Beryllium/Handlers/DirectoryReader.cs`, `Beryllium.Tests/Doubles/FakeLdap.cs`
- Test: `Beryllium.Tests/IdGeneratorTests.cs`

**Interfaces:**
- Consumes: `IdPolicy`, `IIdGenerator`, `IdPolicyException` from Task 2; `LdapConnectionPool.ExecuteAsync(Func<IPooledLdapConnection, CancellationToken, Task>, CancellationToken)`.
- Produces:
  - `public sealed class IdPolicyOptions { public string ContainerDn { get; set; } = "o=Beryllium"; }` and `BerylliumOptions.IdPolicies`
  - `public sealed class IdGenerator(LdapConnectionPool pool, BerylliumOptions options, ILogger<IdGenerator> logger) : IIdGenerator`
  - `LdapErrors.IsTransientForHandlers(Exception)`: `IsTransient` or a refused bind; replaces the private `IsTransient` of `DirectoryReader`
  - in `FakeLdap`: `HashSet<string> SingleValued` (an add that would leave two values fails with `ConstraintViolation`) and `HashSet<string> Unreadable` (left out of reads), both ignoring case

- [ ] **Step 1: Extend `FakeLdap`** as above.
- [ ] **Step 2: Write the failing tests.** Set up as in `DirectoryReaderTests`, with `IdPolicies.ContainerDn = "ou=ids,o=org"`, policy `cn=wfid,ou=ids,o=org` (min `10000000`, max `99999999`, prefix `WFID`, last ID `10000000`), and `DirXML-idPolLastID` in `SingleValued`. `Next()` calls `NextIdAsync("wfid", TestContext.Current.CancellationToken)`; `Last` is the stored last ID.

| Test | Arrange | Assert |
|---|---|---|
| `The_next_id_is_saved_before_it_is_returned` | as set up | `WFID10000001`; `Last` is `10000001`; `Applied` is one `modify` with `delete:DirXML-idPolLastID[1] add:DirXML-idPolLastID[1]` |
| `The_first_id_of_a_policy_is_its_minimum` | no last ID | `WFID10000000`; the `modify` has only the `add:` |
| `When_another_caller_was_first_the_number_after_its_own_is_taken` | `Script` sets the last ID to `10000001` just before the first `modify` | `WFID10000002` |
| `Two_first_callers_do_not_get_the_same_id` | no last ID; `Script` sets it to `10000000` just before the first `modify` | `WFID10000001` |
| `A_lost_answer_skips_a_number_rather_than_issue_it_twice` | `FailOnce("modify ", LdapException.LdapTimeout, afterApply: true)` | `WFID10000002`; `Last` is `10000002` |
| `A_last_id_the_account_cannot_read_is_an_error_not_a_new_start` | `DirXML-idPolLastID` in `Unreadable` | `IdPolicyException`; `Last` is still `10000000` |
| `Ids_asked_for_at_once_are_all_different` | 50 calls started with `Task.Run`, 8 workers | 50 distinct IDs; `Last` is `10000050` |
| `A_used_up_range_waits_for_an_administrator` | last ID `99999999` | `TransientHandlerException` naming `wfid`; nothing in `Applied` |
| `An_unreachable_directory_or_refused_bind_is_tried_again_later` (theory: `ServerDown`, `InvalidCredentials`) | `ConnectError` | `TransientHandlerException` |
| `A_missing_policy_is_an_error` | ask for `nope` | `IdPolicyException` with `cn=nope,ou=ids,o=org` |
| `Missing_rights_are_an_error` (theory: `read`, `modify`) | that operation fails with `InsufficientAccessRights` | `IdPolicyException` with `50` |
| `A_policy_name_cannot_change_the_dn` (theory: `""`, `" x"`, `"x,ou=other"`, `"x+y=z"`, `"x\\2c"`) | | `ArgumentException`; no connection opened |
| `The_log_does_not_hold_the_id` | `RecordingLogger` | no line contains `10000001` |

- [ ] **Step 3: Build.** Expected: errors, `IdGenerator` does not exist.
- [ ] **Step 4: Implement.** The work given to the pool, on one connection:

```
previous = none
repeat:
    entry = read cn=<policy>,<container> (IdPolicy.Attributes); none -> result: missing
    policy = IdPolicy.Read(...)
    if this is a repeat and policy.LastId == previous -> result: the write was refused although nobody else wrote
    next = policy.Next(); null -> result: used up
    modify: delete LastId with policy.LastId (left out when null), add LastId with next
        NoSuchAttribute, AttributeOrValueExists or ConstraintViolation -> previous = policy.LastId, repeat
    result: policy.Format(next)
```

  - The work must hand back each result, including `IdPolicyException`, and the exception is thrown after `ExecuteAsync`: the pool closes the connection when the work throws anything but an `LdapException`.
  - The pool runs the work again after a connection error. It then starts from the top with a fresh read, which is what makes a lost answer safe.
  - Other errors as in `DirectoryReader`: `IsTransientForHandlers` gives `TransientHandlerException`, another `LdapException` gives `IdPolicyException` with `LdapErrors.Describe`, and a cancellation goes through as it is.
  - Log at Debug: the policy, and that a number was issued or another caller was first.
- [ ] **Step 5: Run** `IdGeneratorTests`, `DirectoryReaderTests` and `WriteBackTests`. Expected: all pass.
- [ ] **Step 6: Mutation check** in a scratch copy: replace the delete and add with a replace; leave out the "last ID unchanged" rule; send the first ID as a replace. Expected: a test fails for each.

---

### Task 4: Give it to handlers

**Files:**
- Modify: `Beryllium/Handlers/HandlerConstructor.cs`, `Beryllium/Options/FilterOptions.cs`, `Beryllium/Options/SettingsValidator.cs`, `Beryllium/Options/IdPolicyOptions.cs`, `Beryllium/Options/BerylliumOptions.cs`, `Beryllium/Startup.cs`, `Beryllium/appsettings.json`
- Modify (docs): `Beryllium/README.md`, `CLAUDE.md`, `docs/specs.md`, the comments of `IDirectoryChangeHandler` and `FilterHandlerFactory`
- Test: `Beryllium.Tests/IdGeneratorTests.cs`, `Beryllium.Tests/SettingsValidatorTests.cs`

**Interfaces:**
- Consumes: `IdGenerator`, `IdPolicyOptions` from Task 3.
- Produces:
  - `HandlerConstructor.Problem(Type type, IServiceProviderIsService services, bool canRead = true, bool canIssueIds = true)`, and the same new last parameter on `FilterOptions.Problems`
  - `BerylliumOptions.CanIssueIds`: `CanWriteBack` and `IdPolicies.ContainerDn` not blank
  - `IdPolicyOptions.Problems()`

- [ ] **Step 1: Write the failing tests.**
  - `The_service_gives_a_handler_that_takes_the_generator_its_generator`: like the test of the same kind in `DirectoryReaderTests`, with `WithGenerator(IIdGenerator ids)`.
  - `A_handler_that_takes_the_generator_needs_the_container_and_a_writer_account`: with `canIssueIds: false` the problem contains `IdPolicies:ContainerDn` and `WriterAccount`, also for `IIdGenerator? ids = null`; with `true` it is null; a handler without the generator is not refused.
  - In `SettingsValidatorTests`: `ContainerDn` `ids.org` fails with `Beryllium:IdPolicies: ContainerDn`; `ou=ids,o=org` and an empty one pass.
- [ ] **Step 2: Build.** Expected: errors, `canIssueIds` does not exist.
- [ ] **Step 3: Implement.** Add `IIdGenerator` to `IsForHandlers` and to the list in the "no constructor" message, register `AddSingleton<IIdGenerator, IdGenerator>()` after the reader, check a non-blank `ContainerDn` with `DN.LooksLikeLdapDn`, and add `"IdPolicies": { "ContainerDn": "o=Beryllium" }` with a comment to `appsettings.json`.
- [ ] **Step 4: Update the docs.**
  - README: a section *Issuing IDs* after the text on reading entries, with the settings, the table of attributes, the rights `WriterAccount` needs (read the policy, write `DirXML-idPolLastID`), gaps, what waits and what drops the change, the one-server limit, and this handler:

```csharp
public sealed class WorkforceIdHandler(IDirectoryReader reader, IIdGenerator ids) : IDirectoryChangeHandler
{
    public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
    {
        if (change.ChangeType != DirectoryChangeType.Add)
        {
            return null;
        }

        // The change may be handed over again after a restart: the entry may have its ID by now.
        DirectoryEntry? user = await reader.ReadEntryAsync(change.Dn, ["workforceID"], cancellationToken);
        if (user is null || user.Has("workforceID"))
        {
            return null;
        }

        string id = await ids.NextIdAsync("wfid", cancellationToken);
        return new HandlerResponse(new ModifyEntry(change.Dn, [AttributeModification.Add("workforceID", id)]));
    }
}
```

  - README: `HandlerClass` is missing from "`Name`, `BaseDn` and `HandlerAssembly` are required"; add it.
  - `CLAUDE.md`: the generator in the `Handlers/` and `Beryllium.API/` lines, and the invariant "An ID is saved in its policy before it is returned, by a modify that deletes the last ID that was read; never by a replace."
  - `docs/specs.md` section 8: one sentence each on unique IDs across concurrent callers, and on a used-up range.
- [ ] **Step 5: Run all unit tests.** Expected: 0 failed, 0 warnings in the build.

---

### Task 5: Prove it against eDirectory

**Files:**
- Create: `Beryllium.Tests/Integration/IdGeneratorIntegrationTests.cs`
- Modify: `Beryllium/README.md` ("What was verified", and the list of tests that create objects)

**Interfaces:**
- Consumes: `IdGenerator` from Task 3; the class name and required attributes from Task 1; `LiveContainer`.

- [ ] **Step 1: Write the test** `Two_services_issuing_from_one_policy_never_give_the_same_id`, in the live collection, starting with `LiveContainer.Prepare()`. It creates, as the monitor account, a `berylliumIdPolicy` in the container (min `100`, max `139`, prefix `T`, fill `TRUE`, no last ID) and points `ContainerDn` at the container. It is skipped, saying which file to apply, when the tree does not have the class. Two `IdGenerator`s, each with its own `LdapConnectionPool`, each issue 20 IDs at once.
  - Assert: the 40 IDs are exactly `T100` to `T139`; the stored last ID is `139`; one more call throws `TransientHandlerException`.
  - Write to the test output the result codes eDirectory gives for the two conflicts: deleting a last ID that has changed, and adding a second value. Provoke each once with a direct modify.
- [ ] **Step 2: The user applies** `schema/id-policy-schema.ldif` to the lab. **Ask** for approval of one live run, then run `-namespace Beryllium.Tests.Integration` with `IntegrationTest__Enabled=true IntegrationTest__CreateObjects=true IntegrationTest__CleanupLeftovers=false`. Expected: all pass but the skipped cleanup test, and the container is deleted.
- [ ] **Step 3: If a conflict code is not one of the three in Task 3,** add it to `IdGenerator` and to `FakeLdap`, and run the unit tests again.
- [ ] **Step 4: Record in the README** under "What was verified": the class name, the two result codes, and that the modify is applied as a whole.
