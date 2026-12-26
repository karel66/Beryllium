# HandlerBase: design

Later the same day `HandlerBase` moved to a project of its own as `Beryllium.Drivers.NullDriverBase`; this document keeps the old name.
Its REST calls are in [2026-12-26-rest-calls-design.md](2026-12-26-rest-calls-design.md).

Status: second version, approved 2026-12-26. The first version (functions on the handler) was approved, built and committed
as `383e0e5`, not pushed. Size: small (rework of one public class into two small ones and a builder, tests, documentation).

## Intent

A handler that implements `IDirectoryChangeHandler` switches on the change type itself and builds change records for the
write-back. `HandlerBase` in `Beryllium.API` takes over both: a method per event type, and functions like the source
operations of DirXML Script. It is mainly for people who move logic from DirXML Script to Beryllium (our reading, not stated).

## Goals

- A virtual method for every event type; one that is not overridden does nothing.
- Write-back functions for attributes and objects of the source directory, on an object given to the event method.
- Usable from helper classes, and by handlers that implement the interface themselves.
- Safe with `Workers` above 1, and with tasks that run in parallel within one event.

## Non-goals

- No change to the service, to `IDirectoryChangeHandler`, to the change records or to `pending.db`.
- No immediate writes: the functions collect records, applied after the handler returns.
- No read functions, no destination operations, no DirXML policy language.

## Approaches

1. Functions on the handler, with the event in an `AsyncLocal`. Built first. Hidden state, a `dn` parameter at the end of
   every function that is easy to mistake for a value, and a constant to stand for the event's entry.
2. Functions on the handler, and `Entry(dn)` to choose another entry. Removes the trailing `dn`, keeps the `AsyncLocal`.
3. **An explicit `SourceChanges` parameter together with `Entry(dn)` (chosen by the user).** Nothing hidden. The word
   *source* moves from the function names to the parameter.

## Example

```csharp
protected override Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)
{
    source.SetAttribute("title", "Engineer");
    source.AddAttribute("mail", "a@org", "b@org");
    source.Entry("cn=staff,o=org").AddAttribute("member", change.Dn);
    source.AddObject("cn=new,o=org", "inetOrgPerson").SetAttribute("sn", "New");
    return Task.CompletedTask;
}
```

## Types

All in the namespace `Beryllium.API`; the last three in the folder `WriteBack/`.

**`public abstract class HandlerBase : IDirectoryChangeHandler`.** `HandleAsync` is not virtual: it makes a
`SourceChanges` for the event, calls the method for the change type, and returns `Close()`, also closing it when the
method throws. The exception goes on unchanged and nothing is written. The methods are
`protected virtual Task OnX(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)`:
`OnAdd`, `OnModify`, `OnDelete`, `OnModDn` (renamed or moved), `OnPasswordChange`, and `OnOther` for `Other` and any type a
later version adds.

**`public class SourceEntry`**: one existing entry. The functions return the same object, so calls can be chained; `DeleteObject` ends the chain.

| Function | Effect |
|---|---|
| `Dn` | its DN, the new one after a rename or move by this object |
| `AddAttribute(attribute, params values)` | adds values |
| `SetAttribute(attribute, params values)` | replaces all values with these |
| `DeleteAttributeValue(attribute, params values)` | removes these values |
| `DeleteAttribute(attribute)` | removes the attribute |
| `RenameObject(newRdn)` | renames; the old RDN value is removed |
| `MoveObject(newSuperior)` | moves under another parent, with the same RDN |
| `MoveObject(newSuperior, newRdn)` | moves and renames in one operation |
| `DeleteObject()` | deletes the entry |

**`public sealed class SourceChanges : SourceEntry`**: the event's entry, and everything the event writes.

| Function | Effect |
|---|---|
| `SourceChanges(string dn)` | for handlers that implement the interface themselves, and for tests |
| `Entry(dn)` | another entry; the event's own DN (ignoring case) gives the event's entry itself |
| `AddObject(dn, objectClass)` | creates an entry; returns a `NewSourceEntry` |
| `WriteBackRecord(record)` | adds a `ChangeRecord` as it is |
| `Close()` | ends the event and returns the `HandlerResponse`, or null without records; again, the same one |

**`public sealed class NewSourceEntry`**: an entry being created, with `Dn`, `AddAttribute` and `SetAttribute`. `SetAttribute`
replaces values given to it before.

Values are `params IEnumerable<string>` (written as UTF-8) or `params IEnumerable<byte[]>`: one or several values, an array or a list.

## Rules

- **Order.** Records are applied in the order of the calls. A new entry has the place of its `AddObject`, also when it gets
  attributes after other calls.
- **Grouping.** Consecutive attribute changes to one entry become one `ModifyEntry`, applied all or none, whether chained or
  not. `WriteBackRecord` is never grouped, and so keeps a change apart.
- **No values.** `AddAttribute`, `SetAttribute` and `DeleteAttributeValue` refuse an empty list. Otherwise an empty array
  would make `SetAttribute` remove the attribute; only `DeleteAttribute` does that.
- **`DeleteAttribute`** is written as a replace without values: LDAP (RFC 4511) ignores that when the attribute is not
  there, where a delete fails and takes the grouped changes with it.
- **Mistakes** (null or blank DN, bad attribute name, a null value) throw `ArgumentException` at the call and leave
  the changes before them alone. A missing setting can so never stand for the event's entry.
- **After `Close()`** every function throws `InvalidOperationException`, on all three classes. A task that was not awaited
  then hears that its change is not written.
- **Parallel tasks** within one event may use the same objects. One lock per event guards the records, the DNs and the
  closed flag together; a thread-safe collection would not.
- **Two objects for one other entry** do not know of each other's rename; keep the one `Entry` returned.

`OnDelete`: the event's entry is gone, so only `Entry(...)` and `AddObject(...)` make sense; the XML comment says so.

Documentation also says: write a password with `WriteBackRecord`, or beside `SetAttribute` calls only. A record with a password is not
saved, so after a stop the handler runs again; an `AddAttribute` in the same modify would then make eDirectory refuse both.

## Tests

- Each change type calls its method and only that one; nothing overridden or written returns null.
- Each function with text and binary values, one and several, on the event's entry and on another.
- Grouping, order, new entries (also filled after other calls, and set twice), DN after rename, move and both, escaped commas.
- Empty and null values, and null or blank DNs, are refused and leave the rest alone.
- Two events at once stay apart; parallel tasks within one event lose nothing.
- Calls after the end throw, after a normal end and after an exception; `Close()` twice gives the same response.
- `SourceChanges` works in a handler that implements the interface itself.
- The plugin handler derived from `HandlerBase` loads, writes back and unloads.

To be checked on the live directory, with the user's approval: that eDirectory accepts a replace without values for an
attribute the entry does not have.

## Documentation

`Beryllium/README.md` (*HandlerBase*, and the pointer in *Write-back*), `CLAUDE.md`, the comment of
`IDirectoryChangeHandler`. `docs/specs.md` stays true as it is.

## Left to the builder

How `SourceEntry` reaches the shared state, and `DnParts`, which stays.
