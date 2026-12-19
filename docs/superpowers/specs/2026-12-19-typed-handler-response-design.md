# Typed handler response — design

## Intent

Handlers return the changes Beryllium writes back as LDIF text today (`Task<string?>`). Every handler author has to get
LDIF escaping, folding and base64 right, and a mistake only shows when the service parses the script and refuses it.
Handlers should instead build the changes as objects defined in `Beryllium.API`, which the compiler checks and the
service applies as they are.

## Goals

- `IDirectoryChangeHandler.HandleAsync` returns `Task<HandlerResponse?>`.
- `HandlerResponse` and the change records live in `Beryllium.API`, with no service dependencies.
- The service applies the records directly; LDIF parsing is gone from the service.

## Non-goals and anti-goals

- No LDIF input any more: no `FromLdif` helper, no parser in the API (the user's choice).
- No change to how records are applied: order, WriterAccount, retries, "already applied" checks, bind pause, per-record
  errors, metrics per record, never logging values.
- Handler assemblies built against the old contract break. Accepted: there are no old deployments.

## Approaches

1. **Typed records only** (chosen by the user). Smallest API and no text format to get wrong; handlers that produce
   LDIF would have to be rewritten (there are none outside the tests).
2. Typed records plus `HandlerResponse.FromLdif(text)`, moving the parser into the API. Kept LDIF for those who have it,
   at the cost of a larger API surface. Not chosen.
3. A wrapper type around the LDIF string. Adds a type but none of the checking. Dropped.

## The contract (Beryllium.API)

- `HandlerResponse` (sealed class): `IReadOnlyList<ChangeRecord> Records`; constructor
  `HandlerResponse(IEnumerable<ChangeRecord> records)` (copies; a null record throws `ArgumentException`), also
  `params ChangeRecord[]`; `static HandlerResponse None` (no records). `null` from the handler means the same as `None`.
  A class, not a bare list, so more can be added later without breaking handlers again.
- `ChangeRecord` (abstract record, `string Dn`), with sealed records:
  - `AddEntry(string Dn, IReadOnlyList<EntryAttribute> Attributes)` — at least one attribute.
  - `DeleteEntry(string Dn)`.
  - `ModifyEntry(string Dn, IReadOnlyList<AttributeModification> Modifications)` — at least one modification.
  - `RenameEntry(string Dn, string NewRdn, bool DeleteOldRdn = true, string? NewSuperior = null)` — rename, move or both.
- `EntryAttribute(string Name, IReadOnlyList<byte[]> Values)` — at least one value; a constructor taking
  `params string[]` encodes UTF-8.
- `AttributeModification(ModificationKind Kind, string Attribute, IReadOnlyList<byte[]> Values)` with
  `ModificationKind { Add, Delete, Replace }`; static `Add`, `Delete`, `Replace(string attribute, params string[] values)`
  (UTF-8) and byte-array overloads. `Add` needs a value; `Delete` with none removes the attribute; `Replace` with none
  removes all values.
- `ChangeRecord.ToString()` returns the record as a valid LDIF change record (RFC 2849), values included, so a
  handler author can print or save what they return and feed it to other LDIF tools. Lines end with `\n` and are not
  folded; the record has no trailing blank line. A DN or value that is not a SAFE-STRING (non-ASCII, starting with a
  space, `:` or `<`, ending with a space, or holding CR, LF or NUL) is written base64 (`name:: `). Since the text
  holds values, the service never logs a record through `ToString()`.
- Constructors check what they can without the directory: a non-empty DN, attribute name and RDN, the counts above.
  A violation throws `ArgumentException` in the handler's own code, so it counts as a handler error (logged, event
  dropped), never as a half-applied response. DN syntax is not checked: eDirectory refuses a bad DN per record.

## Service changes

- `PluginFilterHandler` writes back `response.Records` when there are any; `no-password` refusal stays as it is.
  The `invalid-ldif` refusal reason goes away (README metrics table and `BerylliumMetrics` doc updated).
- `WriteBack.ApplyAsync` takes `IReadOnlyList<ChangeRecord>`. Logs name a record by its 1-based number, DN and change
  type, e.g. `record 3 (cn=jane,o=org, modify)`, built from `Dn` and `ChangeType`, never from `ToString()`: no line
  numbers any more, never values. The metrics `change_type`
  label keeps `add`, `delete`, `modify`, `modrdn`.
- `Beryllium/Ldap/LdifParser.cs` and `LdifParserTests` are deleted.

## Tests and docs

- `EchoHandler` (test plugin) returns a `ModifyEntry` built from the filter's settings instead of an LDIF reply.
- `GroupMembershipResponder` returns `ModifyEntry` records; its tests assert on the records.
- `PluginFilterHandlerTests`, `WriteBack` tests and the live `WriteBackIntegrationTests` build records; the
  invalid-LDIF test becomes a test that a record constructor's `ArgumentException` is a handler error.
- New `Beryllium.Tests` unit tests for the API constructors' checks and UTF-8 encoding.
- README "Write-back" section and handler example rewritten for records; the LDIF-fold sentence under "What was
  verified" is dropped. `CLAUDE.md` layout and invariants updated (no LDIF parser; records from the handler's response).

## Left to the builder

Exact XML doc wording, test names, and whether `HandlerResponse` exposes a convenience `IsEmpty`.