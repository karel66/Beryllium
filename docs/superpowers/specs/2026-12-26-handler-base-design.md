# HandlerBase: design

Status: approved 2026-12-26. Size: small (one public class, its tests, documentation).

## Intent

A handler today implements `IDirectoryChangeHandler`: it switches on the change type itself and builds change records for
the write-back. `HandlerBase` in `Beryllium.API` takes over both. A handler overrides a method per event type, and writes
back with functions like the source operations of DirXML Script. It is mainly for people who move logic from DirXML
Script to Beryllium (our reading, not stated).

## Goals

- A virtual method for every event type; one that is not overridden does nothing.
- Write-back functions on the handler for values, attributes and objects of the source directory.
- Safe with `Workers` above 1, where one handler instance handles changes to several entries at once.

## Non-goals

- No change to the service, to `IDirectoryChangeHandler`, to the change records or to `pending.db`. Handlers that
  implement the interface keep working, without a rebuild.
- No immediate writes: the functions collect records, applied after the handler returns, so a handler cannot see whether
  a write succeeded.
- No read functions (`IDirectoryReader` stays the way to read), no destination operations, no DirXML policy language.

## Approaches

1. **Functions on the handler (chosen by the user).** Closest to DirXML Script and to the request. The base class must
   know which event a call belongs to; it keeps that in an `AsyncLocal`, which follows the call through `await`.
2. Functions on an object passed to each event method. Nothing hidden and easier to use from helper classes, but wordier.

Fields on the handler were ruled out: parallel calls would mix their records.

## Event methods

`public abstract class HandlerBase : IDirectoryChangeHandler`. `HandleAsync` is implemented and not virtual. It calls one of
these, each `protected virtual Task Name(DirectoryChangeEvent change, CancellationToken cancellationToken)`:

| Method | `DirectoryChangeType` |
|---|---|
| `OnAdd` | `Add` |
| `OnModify` | `Modify` |
| `OnDelete` | `Delete` |
| `OnModDn` | `ModDn` (renamed or moved; the service reports both as one type) |
| `OnPasswordChange` | `PasswordChange` |
| `OnOther` | `Other`, and any type a later version adds |

The names have no `Async` suffix, as in the request. `HandleAsync` returns the collected records, or null when there are
none. An exception from the method goes on to the service unchanged and nothing collected is written, so
`TransientHandlerException` works as before.

## Write-back functions

All are `protected` and return nothing. `dn` is optional and last; without it the function changes the event's entry.
Because it comes after the value, callers should name it (`dn: "cn=staff,o=org"`). Added after the review: its default is the constant `EventEntry`, not
null, and a null or blank `dn` throws, so that a missing setting or attribute cannot make the event's entry the target.

| Function | Effect |
|---|---|
| `AddSourceAttributeValue(attribute, value, dn)` | adds one value |
| `SetSourceAttributeValue(attribute, value, dn)` | replaces all values with this one |
| `DeleteSourceAttributeValue(attribute, value, dn)` | removes one value |
| `AddSourceAttribute(attribute, values, dn)` | adds several values; at least one |
| `SetSourceAttribute(attribute, values, dn)` | replaces all values; an empty list removes the attribute |
| `DeleteSourceAttribute(attribute, dn)` | removes the attribute with all its values |
| `AddSourceObject(dn, objectClass, params EntryAttribute[] attributes)` | creates an entry |
| `DeleteSourceObject(dn)` | deletes the entry |
| `RenameSourceObject(newRdn, dn)` | renames; the old RDN value is removed |
| `MoveSourceObject(newSuperior, dn)` | moves under another parent, with the same RDN |
| `WriteBackRecord(record)` | adds a `ChangeRecord` as it is, for what the functions do not cover |

The value functions take `string` (written as UTF-8) or `byte[]`; the ones for several values take
`IEnumerable<string>` or `IEnumerable<byte[]>`.

## Rules

- **Order.** Records are applied in the order of the calls.
- **Grouping.** Consecutive attribute changes to one entry become one `ModifyEntry`, which eDirectory applies all or
  none. DNs are compared as text, ignoring case; the same entry written differently only gives a second record.
- **New entries.** Straight after `AddSourceObject`, added values, and set values of an attribute the entry does not have
  yet, become part of the `AddEntry`, so mandatory attributes can be given that way. Any other change starts a modify.
- **`WriteBackRecord`** is never grouped with calls before or after it. It is also the way to keep changes to one entry
  apart, so that one can fail without the other.
- **After a rename or move** of the event's entry, functions without `dn` use its new DN.
- **`DeleteSourceAttribute`** is written as a replace without values, not a delete: LDAP (RFC 4511) ignores that when the
  attribute is not there, where a delete fails and takes the grouped changes with it.
- **Mistakes** (blank DN, bad attribute name, no values) throw `ArgumentException` at the call, from the record classes.
- **Outside an event.** A function called when no event is being handled (the constructor, a timer) or after the event
  method finished (a task not awaited) throws `InvalidOperationException`. Its change could not be written any more.
- **Tasks started and awaited** by an event method may call the functions in parallel.
- **Unloading.** Nothing the base class leaves behind may refer to the handler, or a pause could not unload it. Its
  per-event state holds only types of `Beryllium.API`.

`OnDelete`: the event's entry is gone, so functions without `dn` give records that eDirectory refuses; the service logs
them. The XML comment says so; the class does not block it.

## Tests

- Each change type calls its method and only that one; no overrides or no calls returns null.
- Each function gives the expected record, with text and binary values, with and without `dn`.
- Grouping, new entries, order, and new DN after rename and move, including RDNs with an escaped comma.
- Two events handled at once on one instance keep their records apart.
- Calls outside or after an event throw; an exception from the method reaches the caller.
- A handler in `Beryllium.Tests.Plugin` derived from `HandlerBase` loads, is called, and unloads.

To be checked on the live directory, with the user's approval: that eDirectory accepts a replace without values for an
attribute the entry does not have.

## Documentation

`Beryllium/README.md` (*Handler assemblies*: a section with an example and the function table; a pointer from
*Write-back*), `CLAUDE.md` (the `Beryllium.API` line), `docs/specs.md` (one line in section 8).

## Left to the builder

How the per-event state is stored and locked, and the small internal helper that splits a DN into RDN and parent (the
service's `DN` class is not visible to `Beryllium.API`).
