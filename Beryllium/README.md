# Beryllium

A .NET 10 Windows service that watches NetIQ/OpenText eDirectory and reports object and attribute changes. It implements event capture option **EC-1** from the PROVEN functional specification (section 4.1).

## How it works

- **eDirectory LDAP Event Services**: the service sends the Monitor Events extended operation (`2.16.840.1.113719.1.27.100.79`). eDirectory then streams every create, delete, rename, move, add-value, delete-value, remove-attribute and password-change event as intermediate responses (`…100.81`).
- **LDAP library**: all LDAP traffic uses the managed `Novell.Directory.Ldap.NETStandard` library. `System.DirectoryServices.Protocols` (wldap32) is not used, because it cannot receive the stream of intermediate responses that Monitor Events produces. Connections, TLS, certificate checks and binding are in `Ldap/LdapConnectionFactory.cs`; the event stream is in `Ldap/EdirEventStream.cs` and its notification decoder in `Ldap/EdirEvents.cs`. This departs from assumption A-06 in the PROVEN spec, which names `System.DirectoryServices.Protocols`.
- **Scoping**: events are server-wide. Each entry in `Beryllium:Filters` keeps only events for entries under its `BaseDn` (per `Scope`; for a rename or move, the old or the new DN), on the attributes in `Attributes`, of the types in `ChangeTypes`. The LDAP `Filter` is checked per event, as the event arrives (see *Filter checks*), with a base search on the entry that returns no attributes, limited to `ConnectTimeoutSeconds` (at least 10 s). For a filter that matches everything (`(objectClass=*)` or empty), only value events are checked, to see whether the entry still exists. Deletes, and entries that cannot be read (no rights, referral), are reported on scope alone; an entry that cannot be read is logged as a warning for each filter concerned, also when filters with the same LDAP filter share the search. When the entry is already gone (deleted, renamed or moved in the moments since the event), `Add`, `ModDn` and `PasswordChange` are still reported, but value events are skipped: a delete sends `DeleteEntry` followed by a `DeleteValue` for every value, and those are not reported as separate `Modify` changes. The same applies to value events on the old DN of an entry that has been renamed or moved since. Those trailing removals are skipped without a search: once the event reader has seen an entry's `DeleteEntry`, its `DeleteValue` events received in the next 2 seconds are taken as gone, unless something shows the entry exists again first (a create, a rename or move onto the DN, a value added). The reader sees every event of the stream, also those no filter takes, so a filter that takes no adds (or watches other attributes) still notices the entry was created again. `DeleteAttribute` (a modify that removes all values of a live entry) is always checked, and so are events read back from `pending.db` or kept across a reconnect: during a restart or a gap the entry may have been created again.
- **One change per event**: every eDirectory event is reported as it arrives, as one `DirectoryChangeEvent`. Nothing is grouped or held back; the only state kept is the queue of events not handled yet (see *Pending events*).
  - `ChangeType`: `CreateEntry` → `Add`, `DeleteEntry` → `Delete`, `RenameEntry` and `MoveSourceEntry` → `ModDn` (with `PreviousDn`), `AddValue`/`DeleteValue`/`DeleteAttribute` → `Modify`, `ChangePassword` → `PasswordChange`, any other configured type → `Other`. `MoveDestEntry` is skipped, because the `MoveSourceEntry` that follows names both DNs.
  - `AttributeChanges` holds at most one entry: the attribute and the single value the event carries (`Added` or `Removed`; `Removed` with no value means the whole attribute was removed). There are no old values: one LDAP operation produces several changes, for example a replace gives `Removed` per old value, `Removed` for the attribute and `Added` per new value.
  - The change also carries `FilterName` (the `Name` of the filter that reports it; called `SearchName` before, so handlers built against the older `Beryllium.API` must be rebuilt), `DeliveryId` (unique per filter, kept across replays), `EventType`, `EventId` (DS timestamp `seconds.replica.event`, not unique), `EventTime`, `Perpetrator`, `ObjectClass`, `Syntax` and `Replayed`. `DetectedAt` is when the service received the event, not when the handler runs.
- **Password changes**: reported from the `ChangePassword` event as `PasswordChange`, without values. Value events on `PasswordAttributes` are never reported. The defaults include `privateKey` and `publicKey`, because that is where an LDAP password change shows up on eDirectory. Everywhere (stream events, records a handler returns, entries it reads, and `PasswordAttributes` itself), a name matches case-insensitively, with or without options (`userPassword;binary`, also with spaces before the `;`), and `userPassword` also by its OID, `2.5.4.35`. A name in `PasswordAttributes` that is blank (or only an option such as `;binary`) or begins or ends with spaces stops the service at startup, since it would match nothing.
- **Pending events**: with `PersistPendingEvents` (on by default), every event that passes a filter's check is committed to disk before it is queued for delivery, and deleted once the handler has returned; events the filter rejects are never written. Events still waiting for their check when a session ends or the service stops are written too, marked unchecked; after a reconnect the next session checks them first, from memory (`pending.db` is read only at startup), and after a restart they are checked when read back; they are committed together in batches (not one flush each), so a full check queue is on disk well within the service's 25-second shutdown; a crash loses those, since they were only in memory. Events still queued when the service stops or crashes are therefore handled after the next start, before any new event, with `Replayed = true`. A reconnect does not touch the delivery workers: they run from startup to shutdown, so a handler call under way, a retry wait or a write-back retry goes on while the stream reconnects, and the events queued behind it are handled once, in order. Delivery is **at least once**: if the service stops while a handler is running, that event is handled again, so handlers should cope with repeats (`DeliveryId` identifies an event; `EventId` is not unique). A stop during the write-back of the records a handler returned does not call the handler again (see *Write-back*). A handler that throws does not get the event again. An event whose filter check fails (ending the session) is retried in the next session and dropped, with an error, after 3 failures (at once with `PersistPendingEvents` off, since failures are counted on disk); server-wide errors (connection lost, timeouts, server busy or unavailable, a failed reconnect or bind, a filter the server cannot parse) don't count, since they say nothing about the event. Only events saved to disk are counted (a failing event is saved for this). A dropped event is moved to the `poison_events` table with the last error. An event saved after passing its check is not checked again when replayed, so a handler whose system was down for hours still gets changes to entries deleted or renamed since; one saved unchecked is checked against the directory as it is when read back. Events are kept in one SQLite database, `pending.db` in `PendingEventsDirectory` (default `%ProgramData%\Beryllium\PendingEvents`), in WAL mode with full sync: table `events` holds each filter's queued events in order, `poison_events` the ones set aside, and `progress` how many of an event's write-back records are done. One writer thread commits whatever is queued in one transaction, so a burst costs one flush rather than one per event; an event is queued for delivery only once its batch is committed (the filter checks go on meanwhile), while deleting a handled event is not waited for (if the deletion is lost in a crash, the event is handled again). The database holds DNs and attribute values (never password attributes), so when the service creates the folder, only SYSTEM, Administrators and the account that created it can open it. An existing folder keeps its permissions: if it was created by a console run under another account, the service can't write it and refuses to start, naming the folder and the `icacls` command to fix it (see the install steps). The folder is locked while in use, so a second Beryllium process (a console run next to the service) refuses to start instead of replaying or deleting the service's events; give it its own `PendingEventsDirectory`. Filter names must be unique, since events are stored under them. An event that cannot be read back is moved to `poison_events` and logged; events of a filter that is no longer configured stay in the database, are logged at startup and are not handled. A database that cannot be opened (damaged) stops the service with a message; move it aside to start with an empty one. `Beryllium.exe --pending` lists the pending and set-aside events per filter, also while the service runs; it opens `pending.db` read-only, so it changes none of the service's files. If the disk cannot be written, events are kept in memory only and an error is logged until writing works again.
- **Gaps**: eDirectory cannot replay events, so changes made while no stream is open (service stopped, connection lost, reconnect back-off) are **not reported**. After a reconnect the service logs a warning with the period that was missed. There is no baseline or resync.
- **Filter checks**: the event reader maps each event once and, for every filter whose base DN, scope, attributes and change types match, queues it for the filter check. `FilterCheckWorkers` threads (default 2, 1 to 32; named `Filter check #1`, ...), shared by all filters, each with one LDAP connection, check events as they arrive, so a change is judged against the entry as it is moments after the change, however slow the handler. An entry's events always go to the same thread, so they are checked in order. Filters with the same LDAP `Filter` share one search per event; an answer is never reused for the entry's next event, which may be the change that makes it match or not. A rename or move whose old and new DN fall to different threads is checked on the old DN's thread, after the entry's earlier events, while the new DN's thread holds its place: the entry's later events wait for it there, so the rename is delivered between them. Events read back from disk all go through the check threads in the order they were saved (those checked before are not checked again), and events left unchecked when a session ends are kept, and saved, in the order they arrived, whichever thread had them; the next session checks them in that order, behind what the workers already have and ahead of new events. Each thread queues up to 10,000 events; when one is full the event reader waits for it (eDirectory's events then wait in the stream). When a check thread's LDAP connection has dropped (idle timeout, firewall), it opens a new one and tries again; if that fails too, it ends the session, which reconnects. The service refuses to start if `FilterCheckWorkers` is outside 1 to 32, or if a filter's `Filter` is not a valid LDAP filter (a typo would fail the check of every event).
- **Worker threads and one handler per filter**: events that pass the check go to the filter's delivery worker. Each filter has one worker by default; a worker is an asynchronous loop on the thread pool (named `Filter <name>` in logs) with its own queue and no LDAP connection, so filters run in parallel and a slow handler only delays its own filter. With one worker, a filter's changes are handled one at a time in event order; across filters there is no ordering.
- **More workers per filter**: set a filter's `"Workers": 4` (1 to 32) to handle different entries in parallel. Each event goes to a worker (`Filter <name> #2`, ...) chosen by its entry's DN, so changes to one entry are still handled one at a time and in event order; changes to different entries are not ordered against each other. A rename or move goes to the worker of the new DN, where the entry's later changes go too; changes still queued under the old DN may be sent alongside it. Events replayed after a restart go to the same worker as before. The filter's handler is shared, so with `Workers` above 1 it gets up to that many calls at once (never two for the same entry). When the handler reports a transient failure, the workers of a filter wait together: after a failure none of them calls the handler until the wait is over, then one hands over a probe, and the others go on once it gets through (see **Retries**). The service refuses to start if `Workers` is outside 1 to 32. When a session ends on its own, the check threads finish what is queued within 30 seconds; one still busy then is cancelled (its LDAP connection is dropped) and the events it had are kept for the next session. The delivery workers are not stopped. Stopping the service, also during that wait, cancels check threads and workers at once, without waiting on retries, and leaves in-flight and queued events on disk (with `PersistPendingEvents` off they are dropped, with a warning naming how many); if a handler ignores cancellation, shutdown waits up to 10 seconds for it (the host allows 25 seconds in all) and does not dispose that handler. A handler that ignores cancellation never holds up a reconnect, for its filter or any other. Should a worker itself fail (not its handler, whose errors are logged per event), it logs the error and goes on with its next event after a pause (1 s, doubling up to a minute while failures repeat); the event it failed on stays on disk and is handed over again at the next start.
- **Loopback prevention**: `Beryllium:WriterAccount` (`{ "User": "<dn>", "Password": "…" }`) is the one account Beryllium writes back as (see *Write-back*). Changes whose perpetrator is that DN are reported to no filter (compared case-insensitively, ignoring spaces around `,` and `=`), so no handler reacts to writes made on any handler's behalf. They are dropped on the reader side, before they are checked, queued or saved, and logged at `Debug`. Without a `Password` the account only marks changes to skip; without a `WriterAccount` nothing is skipped and nothing is written back. Changes made by other tools under that account are not reported either, so give Beryllium an account of its own. The service refuses to start if its user is not an LDAP DN. Verified live by the loopback integration test: two filters watch a temporary container; a change by the monitor's account (`Beryllium:Credentials`) reaches both, a change by the `WriterAccount` reaches neither.
- **Handlers**: every filter names the .NET assembly that handles its changes in `"Assembly": "Acme.Handlers"` (see *Handler assemblies*); the service refuses to start if a filter has none, or if the assembly is missing or has no handler class. Each filter gets its own handler object, created when the service starts and kept until it stops, across reconnects. Every change is written to the log file (and to the console in a console run) before the handler gets it, as a `DirectoryChangeEvent`, and to the filter's own trace file if it has one (`TraceFile`, see *Logging*).
- **Retries**: a handler that throws `Beryllium.API.TransientHandlerException` (the system it talks to is down or busy) gets the same event again after 1 s, doubling up to `Handlers:MaxRetryDelaySeconds` (300), each wait randomized by ±25 % so filters sharing a system do not retry in step, or after the exception's `RetryAfter` (plus up to 25 %, never earlier), until it succeeds. Calls already under way when the wait starts do not double it, but a longer `RetryAfter` from one of them makes it longer. The wait is per filter, not per worker: while it runs none of the filter's workers calls the handler, so a system that is coming back is not hit by every worker at once. When the wait is over, one worker hands its event over as a probe: another transient failure starts a wait twice as long, while any other outcome (success, or any other exception) lets all workers go on and resets the wait to 1 s; the filter's later events wait (with more than one worker, only those on the same worker), keeping the order, and stay in `pending.db`. Any other exception is logged as an error and the event is dropped: it is not handed over again. Since delivery is at least once (a stop or crash during a retry hands the event over again later), a handler should ignore a `DeliveryId` it has seen.

## eDirectory prerequisites

- The bind account needs rights to monitor events. In practice that means an administrator, or an account with Supervisor rights to the server object. It also needs Browse rights on the entries and Read/Compare rights on the monitored attributes.
- The LDAP Server object limits the event load. Check the monitor-events setting there if the stream is refused.
- Events are raised only for the partitions held by the server you connect to. Point `Host` at a server that holds replicas of every monitored container.
- LDAPS (636): the eDirectory CA must be trusted in the Windows **Local Machine** store. If it isn't, set `TrustedCertificateThumbprint`.

## What was verified against eDirectory 9 (xiam.local, 2026-12-06)

- **Notification layout**: the data element is a constructed `[APPLICATION n]` element (`0x60|n`) that holds the fields directly. It is not an OCTET STRING, as Novell's source suggests.
- **Value events**: two undocumented fields follow the verb, an INTEGER and a 6-byte OCTET STRING. They are ignored.
- **Names and types**: DNs are LDAP DNs, the class is the LDAP class name (`Person`, `inetOrgPerson`), and the syntax is the LDAP syntax OID.
- **Values (OI-01)**: values are LDAP string representations. Seen so far for Generalized Time (`20261206214631Z`) and Telephone Number (`+372 0000 0000`).
- **An LDAP replace** arrives as `DeleteValue` for each old value, then `DeleteAttribute` (no value), then `AddValue` for each new value. On an empty attribute there is no `DeleteValue`. A delete arrives as `DeleteValue` plus `DeleteAttribute`. Each is reported as its own change.
- **Timestamps**: `DeleteValue`, `RenameEntry` and `MoveSourceEntry` carry the timestamp of the value or entry being changed (when it was created), not of the change. `EventTime` is that raw timestamp. `ChangeTime` is the time to use: `EventTime` for other events, and `DetectedAt` (when the service received the event) for these three. The log shows `ChangeTime`.
- **Background noise**: logins make the server object (`cn=<server>-nds,…`) update `loginTime`, `lastLoginTime` and `modifiersName` on the account. Keep those attributes in `IgnoredAttributes`.
- **End to end**: setting and clearing `telephoneNumber` on a user under `ou=users,o=org` is reported live as `AddValue`, then `DeleteValue` and `DeleteAttribute` changes, each with its value and perpetrator.

- **Rename** (verified by the rename/move integration test): `DeleteValue` of the old RDN value, `AddValue` of the new one, then `RenameEntry` with `entry` = old DN and `newDN` = the full new DN. Reported as `ModDn` from `RenameEntry`, plus the two `Modify` changes on the RDN attribute.
- **Move** (verified): `MoveDestEntry` comes **first**, with `entry` = new DN and no `newDN`, followed by value events re-adding the entry's values at the new DN. `MoveSourceEntry` comes last, with `entry` = old DN and `newDN` = full new DN. Reported as one `ModDn` from `MoveSourceEntry`; the re-added values are reported as `Modify` changes on the new DN.
- **Create**: `CreateEntry` then `AddValue` for every value, including operational ones such as `GUID` and `creatorsName`. **Delete**: `DeleteEntry` then `DeleteValue` for every value. Internal `Obituary` values also appear during rename, move and delete.
- **Password change** (verified by the password integration test): an LDAP `userPassword` replace produces a `ChangePassword` event plus `DeleteValue`/`AddValue` on `privateKey` and `publicKey`, with no event on `userPassword`. `ChangePassword` uses the general event format, not the entry format: `[1]` time, `[2]` milliseconds, `[3]` verb, `[4]` process, `[5]` perpetrator, `[7]` values (container DN, entry DN, an integer and 6 bytes). Its timestamp has no replica or event counter (`seconds.0.0`). Events the decoder does not understand are logged at `Debug` with their event type, data type and length, and with their raw bytes only when their data type holds no values: value and general event data, bindery and debug data, and data whose header cannot be read may hold a password attribute's value, so their bytes are never logged (also not in the warning for a notification that cannot be decoded at all).
- **Write-back** (verified by the write-back integration test, 2026-12-19): add, modify (replace and multi-valued add), rename with `DeleteOldRdn` (the old RDN value is gone afterwards), UTF-8 values and delete, all over one pooled connection. A modify of a missing entry answers 32 with `NDS error: no such entry (-601)`, and the records after it are still applied. eDirectory keeps telephone numbers as given.
- **Reading entries** (verified by the directory-reader integration test, 2026-12-20): when the `CreateEntry` change of a new user is handled, a read of the user already returns every attribute it was created with (`cn`, `sn`, `mail`, both `telephoneNumber` values). Reading all attributes (`*`) also returns `ACL`, but not `GUID`; `GUID`, named, comes as 16 bytes. `userPassword` is not returned. A malformed DN is refused by the server with 34 (invalid DN syntax), which the reader turns into `DirectoryReadException`.
- **groupMembership** (verified by the group-membership integration test, 2026-12-19): writing a user's `groupMembership` over LDAP does not change the group's `member`; each added value arrives as its own `AddValue` event, and a removed one as `DeleteValue` with the group's DN. Adding `member` back from a write-back works as a separate account (the `WriterAccount`) with no "value exists" conflict.

The `IntegrationTest` switches are in `appsettings.Development.json` (copied next to the test exe and read by the integration tests only; the service ignores the section, and outside Development does not load the file). Environment variables such as `IntegrationTest__Enabled=false` override them.

The rename/move, password, loopback, write-back, group-membership and directory-reader tests create objects (the password test a throwaway user), so they need `IntegrationTest:CreateObjects=true` in addition to `IntegrationTest:Enabled`. They work only inside a temporary `ou=beryllium-test-<id>` container under `IntegrationTest:TempParentDn` (default `o=org`) and delete it afterwards. After a move, eDirectory answers deletes with `Busy` (51) until it has finished the move in the background, so the tests retry. If a test crashes and leaves a container behind, run the tests with `IntegrationTest:CleanupLeftovers=true`: that deletes every `ou=beryllium-test-*` container directly under `TempParentDn`, and nothing else.

## Configure

Settings are read from two files, in this order:

1. `appsettings.json` next to `Beryllium.exe`: the shipped defaults, replaced by each new release.
2. `..\config\appsettings.json`, the **server settings file**: one folder up from `Beryllium.exe`, then `config`. With the install folder below that is `C:\Services\config\appsettings.json`. It is not part of the published package, so a new release never overwrites it. Put each server's own values here (`Host`, `Credentials`, `WriterAccount`, certificate settings, filters' `Assembly`, ...). It is optional; the log says at startup whether it was found.

A setting in the server file overrides the same setting in `appsettings.json`; settings it leaves out keep their shipped value. User secrets (in Development), environment variables (`Beryllium__Host`) and command-line arguments (`--Beryllium:Host=...`) override both. Changes take effect when the service is restarted. The repository has a template in `config\appsettings.json`, which `dotnet run` also picks up during development.

Lists such as `Filters` merge by position, not by name: the first filter in the server file overrides the first one in `appsettings.json` setting by setting (as the password environment variables below do). So either keep `Filters` in one file, or override single values by index.

If another service installed in `C:\Services` (Rubidium, for example) also reads `C:\Services\config\appsettings.json`, both read the same file; their sections don't overlap, but each service account can read the other's settings.

`Beryllium` settings: `EventTypes` takes the names in `Ldap/EdirEvents.cs` or raw eDirectory event numbers.

The connection settings are checked at startup, and a value out of range stops the service with a message naming it:

| Setting | Default | Meaning |
|---|---|---|
| `Port` | `636` | LDAP port, 1 to 65535 |
| `ConnectTimeoutSeconds` | `30` | longest wait for each step of opening a connection (TCP connect, TLS, bind), 1 to 3600 |
| `KeepAliveSeconds` | `60` | interval of the root DSE read that checks the event connection is alive, 0 (off) to 86400 |
| `ReconnectDelaySeconds` | `5` | first wait before reconnecting after the event stream is lost, 1 to 86400; it doubles from there, each wait randomized by ±25 % (never above `MaxReconnectDelaySeconds`) so services that lost the same server do not all reconnect at once, and starts again from here after a session that ran over 5 minutes |
| `MaxReconnectDelaySeconds` | `300` | longest wait between reconnects, from `ReconnectDelaySeconds` to 86400 |

A filter's `BaseDn` must be an LDAP DN (`ou=users,o=org`).

### Credentials

The account the monitor binds with (it needs administrative rights to monitor events) is `Beryllium:Credentials`. `Beryllium:WriterAccount` has the same form; it is the one account Beryllium writes back as (see *Write-back*), for all filters, and its changes are reported to no filter (see *Loopback prevention*). Its `Password` is optional: without one the account only marks changes to skip. An account section takes only `User` and `Password`; any other key (a typo such as `"Dn"` or `"Pasword"`) stops the service, since it would bind nothing and leave the account anonymous, the writer account without its password (no write-back) or without its DN (no loopback prevention). So does an account given as one value instead of a section (`"WriterAccount": "cn=a1,o=sys"`). The form is:

```json
"Beryllium": {
  "Credentials": { "User": "cn=admin,ou=users,ou=administration,o=sys", "Password": "<output of Beryllium.exe --protect>" },
  "WriterAccount": { "User": "cn=a1,ou=accounts,ou=administration,o=sys", "Password": "<output of Beryllium.exe --protect>" },
  "Filters": [
    { "Name": "users", ..., "Assembly": "Acme.Handlers", "Workers": 1 }
  ]
}
```

`Password` is never the password itself but a value from `Beryllium.exe --protect`, encrypted for a certificate: anyone with the certificate's public part can make a value, but only accounts allowed to use its private key can read it. Give that access to the service account only (SYSTEM and administrators can always get at the key). The service finds the certificate by itself, in `LocalMachine\My` (or `CurrentUser\My`); its expiry doesn't matter for decrypting. A plain password, a damaged value, a value for a certificate that isn't installed, or a key the service account can't use stops the service at startup with a message saying which.

Make the certificate once per server (elevated PowerShell), give the service account read access to its private key, and export the public part for making values elsewhere:

```powershell
$cert = New-SelfSignedCertificate -Subject "CN=Beryllium credentials" -Type DocumentEncryptionCert `
  -CertStoreLocation Cert:\LocalMachine\My -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable `
  -Provider "Microsoft Software Key Storage Provider" -NotAfter (Get-Date).AddYears(10)
$key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert).Key.UniqueName
icacls.exe "$env:ProgramData\Microsoft\Crypto\Keys\$key" /grant "NT SERVICE\Beryllium:R"
Export-Certificate -Cert $cert -FilePath C:\Services\config\beryllium.cer
$cert.Thumbprint
```

(certlm.msc does the same grant: the certificate's *All Tasks → Manage Private Keys*.) Put the thumbprint in the server settings file:

```json
"Beryllium": { "Encryption": { "Certificates": [ "<thumbprint>" ] } }
```

Then run

```powershell
C:\Services\Beryllium\Beryllium.exe --protect
```

type the password twice (it is not shown), and put the printed value (`cms:…`) in `Password`, best in the server settings file. `"<password>" | Beryllium.exe --protect` reads it from input instead. `--protect --certificate <thumbprint or .cer file>` chooses the certificate on the command line, so a value can be made on another computer from `beryllium.cer` alone; that computer can't decrypt it. `Encryption:Certificates` is read only by `--protect`.

To replace the certificate, list both thumbprints in `Certificates` (a value made then decrypts with either), run `--protect` again for each password, and remove the old certificate once every value is new. `--protect` refuses an expired certificate. A value decrypts only where its certificate and private key are installed, so copying the settings file to another server does not give the passwords away; run `--protect` there for that server's certificate.

The values can also be set as environment variables, e.g. `Beryllium__Credentials__Password` or `Beryllium__WriterAccount__Password`, and a filter's settings by its position in `Filters` (0 = first), e.g. `Beryllium__Filters__0__Assembly`. Without `Beryllium:Credentials` the monitor binds anonymously, which eDirectory refuses for event monitoring.

For development, `appsettings.Development.json` holds the lab host, credentials and a certificate thumbprint in `CurrentUser\My` (no elevation needed to make one: use `-CertStoreLocation Cert:\CurrentUser\My` and skip the icacls step), and `--protect` reads it when `DOTNET_ENVIRONMENT=Development`. Those encrypted credentials decrypt only on the computer that has that certificate.

### Handler assemblies

A handler is a class in a .NET assembly (a `.dll`) that Beryllium loads at startup. The assembly lives in the
handlers folder, `Handlers:Path` (default `Handlers`, taken from the folder of `Beryllium.exe` when relative; with the
install folder below that is `C:\Services\Beryllium\Handlers`), either in a folder of its own with its dependencies,
`Handlers\Acme.Handlers\Acme.Handlers.dll` (the output of `dotnet publish` for the handler project), or directly as
`Handlers\Acme.Handlers.dll`. A filter names it without the `.dll`:

```json
"Beryllium": {
  "Handlers": { "Path": "Handlers", "MaxRetryDelaySeconds": 300 },
  "Filters": [
    { "Name": "users", "BaseDn": "ou=users,o=org", "Assembly": "Acme.Handlers", "Workers": 1, "Target": "https://idm.example/users" }
  ]
}
```

The assembly references `Beryllium.API` (plain `net10.0`, no Windows dependency) and has exactly one public,
non-abstract class implementing `Beryllium.API.IDirectoryChangeHandler`:

```csharp
public sealed class UserHandler(IConfigurationSection settings, ILogger<UserHandler> logger) : IDirectoryChangeHandler
{
    public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
    {
        // Act on the change; return the changes for Beryllium to write back, or null.
        return null;
    }
}
```

- **Constructor**: Beryllium creates one instance per filter. Its constructor may take `ILogger<T>`, `TimeProvider`,
  `IConfiguration` (all settings), `IDirectoryReader` (see *Reading entries*) and `IConfigurationSection`: the filter's
  own section, `Beryllium:Filters:<n>`, so a handler reads its own settings (like `Target` above) from the filter that
  uses it. Of the public constructors whose
  parameters the service can all give (or that have default values), the one with the most parameters is used, or the
  one marked `[ActivatorUtilitiesConstructor]`; other constructors, such as one for the handler's own tests, are
  ignored. A constructor that throws stops the service with the error, when the monitor starts.
- **Calls**: with `Workers` above 1 the handler gets up to that many calls at once (never two for the same entry), so
  it must be thread-safe. Calls are cancelled when the service stops; a handler that ignores the token delays shutdown.
- **Reading entries**: an event carries only the attribute that changed. A handler that needs other attributes of the
  entry (its `GUID`, `uid`, `mail`) or another entry (a group's `member` values) takes `IDirectoryReader` and calls
  `ReadEntryAsync(dn, attributes, ct)`, rather than bringing its own LDAP library, TLS setup and credentials. It reads
  one entry (a base read) as the `WriterAccount`, over the write-back pool (see *Write-back*), so it shares those
  connections, timeouts and bind pause; it needs the account's password, and a handler that takes the reader without
  one stops the service at startup. It returns a `DirectoryEntry` (values as bytes, `GetString`/`GetStrings` for
  text), or null when there is no such entry. No attributes named reads all user attributes (`*`, which in eDirectory
  includes `ACL`); operational ones such as `GUID` must be named. Values of `PasswordAttributes` are never returned, even when named. A connection error, a busy
  server or a refused bind of the `WriterAccount` throws `TransientHandlerException` (the event is tried again); any
  other refusal (no rights, bad DN) throws `DirectoryReadException` with the LDAP result code. The read shows the entry
  as it is when the handler runs: after a backlog or a restart it may have changed since, or be gone. When a
  `CreateEntry` change is handled, the entry already has every attribute it was created with (see *What was verified*).
- **Result**: a `HandlerResponse` of change records, applied as described in *Write-back*; `null` means nothing to write
  back. `TransientHandlerException` asks for the event again (see *Retries*); any other exception drops it.
- **Disposal**: a handler that implements `IDisposable` or `IAsyncDisposable` is disposed when the service stops (not when the event stream reconnects). One whose worker is still inside it at shutdown is not disposed.
- **Loading**: each assembly is loaded once, in a load context of its own, so handlers can use their own versions of
  libraries: a library in the handler's folder is the handler's even when the service has its own copy, and only what
  the handler does not bring (the .NET framework) is the service's. `Beryllium.API` and the `Microsoft.Extensions.*`
  libraries the service has are always the service's, so the types match; a copy in the handler's folder is ignored,
  and a handler built against a newer version of one than the service has does not load (two copies would split
  `ILogger<T>` and `IConfiguration` into types that are not the service's). Loading runs the assembly's code with the service
  account's rights, so only put trusted assemblies in the handlers folder and let only administrators write to it.
- **Checked at startup**: a filter without `Assembly`, a name with a path or `.dll`, an assembly that is missing or does
  not load (also one built against a newer `Beryllium.API` or `Microsoft.Extensions.*` than the service's), one with no handler class or more than one, or a handler class with no constructor the service can call (it asks for something the service does not have, or two constructors tie) stops the service with a message naming the filter.

| Setting | Default | Meaning |
|---|---|---|
| `Handlers:Path` | `Handlers` | folder of the handler assemblies, relative to `Beryllium.exe` or absolute |
| `Handlers:MaxRetryDelaySeconds` | `300` | longest wait between retries of a transient failure (and of write-back), 1 to 86400 |

### Write-back

A handler can return changes for Beryllium to make in eDirectory: a `HandlerResponse` of change records, which
`HandleAsync` returns. Beryllium applies them in order, bound as `Beryllium:WriterAccount`, which
therefore needs a `Password`; it is the same account for every filter. Changes it makes are reported to no filter
(*Loopback prevention*), not even to other filters: one filter's write-back does not reach another filter's handler.

```csharp
return new HandlerResponse(
    new ModifyEntry("cn=jane,ou=users,o=org",
    [
        AttributeModification.Replace("title", "Engineer"),
        AttributeModification.Add("mail", "jane@xiam.local"),
    ]),
    new RenameEntry("cn=jane,ou=users,o=org", "cn=jane.doe"));
```

- **Records**: `AddEntry` (DN and attributes), `DeleteEntry`, `ModifyEntry` (DN and `AttributeModification.Add`,
  `Delete` or `Replace`, applied in order, all or none) and `RenameEntry` (new RDN, `DeleteOldRdn`, optional
  `NewSuperior`). Handlers cannot add record types. Values are UTF-8 strings or, for binary attributes, byte arrays.
  `Replace` or `Delete` with no values removes the attribute. An attribute named twice in an `AddEntry` (in any case)
  gets the values of both. A record is a plain value: its constructor checks it
  (a blank DN, an `AddEntry` without attributes, an `Add` without values, an attribute name that does not start with a
  letter or digit, and a new RDN that is not one RDN, such as a whole DN, a part without an attribute type or value (only spaces count as none; a space
  value is written `cn=\ `), one ending in an unescaped `\`, or one with CR, LF or NUL, throw `ArgumentException`), and `HandlerResponse`
  and each record copy their lists, so changing a list afterwards changes nothing. Beryllium does not otherwise parse
  DNs; eDirectory refuses a bad one. A `,` in an RDN value is escaped (`cn=Doe\, Jane`); to move an entry, set `NewSuperior`.
- **Nothing to apply**: `null`, `HandlerResponse.None`, or a response with no records. No connection is opened.
- **All or nothing up front**: the records are checked when the handler builds them, so a mistake there is an exception
  in the handler (logged, the event is dropped, nothing is written). Beryllium then checks that the `WriterAccount` has a
  `Password`; without one, none of the records is applied. The error names the cause and the event, never a value. The event counts as delivered either way: it is not handed over again.
  A record's `ToString()` is its LDIF (RFC 2849), values included, so a handler should not log records that may carry
  secrets such as a password; log the DN and `ChangeType`.
- **Server down**: when eDirectory is unreachable or busy, or does not answer an operation within
  `Pool:OperationTimeoutSeconds`, Beryllium tries again from the first record not yet applied,
  waiting 1 s, doubling up to `Handlers:MaxRetryDelaySeconds`, randomized by ±25 %, for as long as it takes; the event stays
  pending and the filter's later events (on the same worker) wait, so order is kept. A record whose answer was lost
  with the connection may already be applied; tried again, "already exists" for an add, "no such object" for a delete,
  and for a rename the old DN gone with the new one present, count as done. For a modify, "value exists" or "no such
  attribute" counts as done only when the entry is found as the whole modify leaves it, compared by eDirectory: a modify
  is all or nothing, so one conflict alone does not show that the first try arrived. An attribute's modifications are
  followed in order, since later ones build on earlier ones: after a replace or a whole delete the attribute must have
  exactly the values that leaves (a replace then an add: both values); otherwise the values last added must be there
  and the values last deleted gone.
- **Stop or crash during write-back**: with `PersistPendingEvents` on, the records a handler returns are saved with the
  event in `pending.db` (one commit) before any is applied, and as each record is done it notes how many are (queued
  for the writer thread, not waited for; the writer commits what is queued before the service closes it). The count is
  kept in a small table of its own (`progress`), not in the event's row, so noting it costs the same however many
  records the event has. After a
  restart, also one that came while a record was under way, the event's write-back goes on from the first record not
  done, without calling the handler
  again, so work the handler did for the event (calling another system, updating a database) is not repeated. Its
  records are applied with the "already applied" results above counting as done, since the stop may have come after a
  record was sent. Records that set a password attribute (`PasswordAttributes`, `userPassword` among the defaults) are
  not saved, since password values never go to disk; nor are any if saving fails (logged as a warning). Those events,
  and one whose service stopped between the handler's return and that commit, are handed to the handler again after a
  restart (`Replayed`), which returns the records again; make them safe to apply twice where possible
  (`AttributeModification.Replace` rather than `Add`). Without a restart nothing that happens while writing back makes
  Beryllium call the handler again.
- **Bind refused**: when eDirectory refuses the bind as the `WriterAccount` (wrong or expired password, account
  locked), it is not tried again: the records not yet applied count as failed, an error names the account, and the
  event is done. For `Pool:BindPauseSeconds` after that, write-back does not bind at all (responses of every filter
  fail at once with the same error), so retries from every worker cannot trip intruder detection and lock the account.
  Until a bind has worked (at startup, again after a refusal, and once every connection has been closed as idle, since
  the password may have expired meanwhile), write-backs bind one at a time, so when the first
  responses of many workers arrive together with a wrong password, eDirectory sees one failed bind, not one per worker.
- **Refused by eDirectory**: any other LDAP error (no rights, schema violation, no such object, ...) is logged as an error
  with the record's number, DN, change type and the server's message, e.g. "record 3 (cn=jane,ou=users,o=org, modify)", and counted as failed. The records after it
  are still applied, each on its own, so a record that depends on a failed one (a change to an entry whose add failed)
  fails as well and is logged too. The event is done when every record is applied or failed.

Connections of the `WriterAccount` are kept in one pool shared by all filters, so a write-back does not open, secure
and bind a connection each time. Handlers' reads (`IDirectoryReader`) use the same connections. The pool has at most as many connections as all filters together have `Workers`, up
to `MaxConnections`. eDirectory, firewalls and load balancers
drop idle connections without telling the client, so a connection idle for `ValidateAfterSeconds` is checked with a root
DSE read before it is used, and one idle for `IdleTimeoutSeconds` is closed. A connection that breaks during a write is
closed, and the write goes on over a new one. The library sets no time limit on writes, so Beryllium does: an operation
with no answer within `OperationTimeoutSeconds` closes its connection and goes on over a new one, as for a broken one.
The library waits for an answer on the calling thread before it hands back control, so each operation runs on its own
thread pool thread, which the timeout or a service stop can give up on at once; the operation also carries that time
limit to the library, which releases the thread then, and the connection is closed without waiting for it.
The library limits only the TCP connect, so Beryllium limits the TLS handshake and the bind of every connection (the
event stream's, the filter checks' and the pool's) to `ConnectTimeoutSeconds` each, and the Monitor Events request and
the event stream's keep-alive read too (the keep-alive to at least 10 seconds);
past that the connection is dropped and it fails as an LDAP timeout, so a server that accepts connections and then
stalls makes the session reconnect instead of hanging it. Opening a pool connection is also limited to
`ConnectTimeoutSeconds` plus `OperationTimeoutSeconds` in all; a write that fails this way is tried again as for a
server that is down.

| Setting | Default | Meaning |
|---|---|---|
| `Pool:MaxConnections` | `8` | most connections of the writer account, 1 to 64 |
| `Pool:ValidateAfterSeconds` | `60` | idle time after which a connection is checked before use, 0 (always) to 86400 |
| `Pool:IdleTimeoutSeconds` | `300` | idle time after which a connection is closed, 1 to 86400 |
| `Pool:OperationTimeoutSeconds` | `30` | longest wait for eDirectory to answer one write-back operation, 1 to 3600 |
| `Pool:BindPauseSeconds` | `300` | after a refused bind, how long write-back does not bind, 0 to 86400 |

### Logging

Beryllium writes its log, including every reported change, to rolling text files, not the Windows Event Log. Settings are in `FileLogging`:

| Setting | Default | Meaning |
|---|---|---|
| `Directory` | `logs` | Log folder. The shipped `appsettings.json` sets the absolute path `C:\Services\Beryllium\logs`, the install folder below; change it if you install elsewhere. A relative path is taken from the folder of `Beryllium.exe`. Environment variables are expanded, e.g. `%ProgramData%\Beryllium\logs`. In JSON, double each backslash. Created if missing. |
| `MinimumLevel` | `Information` | `Verbose`, `Debug`, `Information`, `Warning`, `Error` or `Fatal`. Framework messages (.NET hosting) are kept at `Warning` and above, except start and stop messages. `Debug` logs every raw event (its type, entry, attribute and perpetrator, without its value; events the decoder does not understand log their type and length, and their raw bytes only for data that holds no values). |
| `RollingInterval` | `Day` | When to start a new file: `Year`, `Month`, `Day`, `Hour` or `Minute`. `Infinite` keeps one file, `beryllium.log`, split only by the size limit. |
| `RetainedFileCount` | `31` | Number of files kept; older ones are deleted. |
| `FileSizeLimitMB` | `50` | A new file is started early when the current one reaches this size. |

Files are named `beryllium-20261209.log` (with `_001`, `_002`, … when the size limit splits a day). Each line is `yyyy-MM-dd HH:mm:ss.fff zzz [LVL] message`.

**Filter trace files.** A filter can also have a file of its own: `"TraceFile": "users-.log"` in its entry in `Filters`. It gets a copy of every line about that filter: each change before the handler gets it, the handler's own log lines while it handles a change, retries, dropped events, write-back results, and the filter's check and worker messages (of all its workers, including those still running at shutdown). Lines are matched to the filter by its `Name`, so a name may not begin or end with spaces (the service refuses it). The main log keeps all of them too. A relative path is taken from `FileLogging:Directory` (`"traces\\users-.log"` puts it in a subfolder, created if missing); environment variables are expanded. The file uses the main log's `MinimumLevel`, `RollingInterval`, `RetainedFileCount` and `FileSizeLimitMB`, and the date goes before the extension (`users-20261209.log`). Leave `TraceFile` out, or empty, for no trace file. The service doesn't start if a trace file is not a file name (a folder, a path ending in `\`, characters Windows doesn't allow in names, such as `?`, `:` or `*`), if its folder can't be written, if two filters name the same file, or if a filter names the main log file; the error names the filter. A trace file holds DNs and attribute values like the main log, so keep its folder just as closed.

The log holds DNs and attribute values, so keep the folder readable only by administrators and the service account. In a logged value, CR and LF are written as `\r` and `\n`, other line breaks and control characters (but tab) as `\uXXXX`, and a backslash as `\\`, so a value cannot start a log line of its own. When run in a console (not as a service), lines also go to the console. If the `FileLogging` settings are invalid or the folder can't be written, the service doesn't start; that error happens before there is a log file, so it shows only on the console or in the Service Control Manager's error. Configuration errors found later (in `Beryllium`) are written to the log file, and so is a bad `TraceFile`: the main log is then opened on its own to report it.

### Metrics

The service publishes its state as .NET metrics (meter `Beryllium`, `System.Diagnostics.Metrics`), so it can be
watched and alerted on without reading the log or running `--pending`:

| Instrument | Type | Tags | Meaning |
|---|---|---|---|
| `beryllium.stream.connected` | gauge | | 1 while an event stream is open, 0 while reconnecting or stopped |
| `beryllium.stream.idle` | gauge (s) | | time since the last event was read (or since the stream opened); only while connected |
| `beryllium.stream.events` | counter | | events read from eDirectory |
| `beryllium.stream.sessions` | counter | | streams opened: the first, then one per reconnect |
| `beryllium.stream.failures` | counter | | sessions that ended with an error |
| `beryllium.check.queue.depth` | up-down counter | `checker` | events waiting for the filter check |
| `beryllium.delivery.queue.depth` | up-down counter | `filter` | events waiting in memory for delivery, also while the stream reconnects |
| `beryllium.spool.pending` | up-down counter | `filter` | events in `pending.db` (as `--pending` shows; read at most every 5 s) |
| `beryllium.spool.poison` | up-down counter | `filter` | events in the `poison_events` table |
| `beryllium.handler.duration` | histogram (s) | `filter`, `outcome` | one handler call; outcome `success`, `retry` (`TransientHandlerException`) or `failed` (any other exception) |
| `beryllium.handler.retries` | counter | `filter` | calls made again after a transient failure (counted when the wait ends) |
| `beryllium.handler.dropped` | counter | `filter` | events dropped because the handler threw |
| `beryllium.delivery.lag` | histogram (s) | `filter` | from reading an event to delivering it, including time pending across restarts |
| `beryllium.ldap.pool.connections` | up-down counter | `account`, `state` | open write-back connections, `busy` or `idle` |
| `beryllium.ldap.pool.reconnects` | counter | `account`, `reason` | pooled connections found broken (`connection-error`) or dead after idling (`stale`) and replaced |
| `beryllium.writeback.records` | counter | `filter`, `change_type`, `outcome` | Records from handlers: `applied` or `failed` |
| `beryllium.writeback.refused` | counter | `filter`, `reason` | responses none of whose records were applied: `no-password` |

With `PersistPendingEvents` on (the default), every filter configured gets a `spool.pending` and `spool.poison` value,
0 when it has none, so an alert sees 0 rather than no data; with it off there is no spool and these two are not reported
at all. When `pending.db` cannot be read (busy for over a second, or damaged) they are left out of that collection
rather than reported as 0. Gauges for queues and the stream are reported only while the monitor runs.

Ways to read them:

- **dotnet-counters**, for a look on the server (run it as an administrator or as the service account):
  `dotnet-counters monitor --name Beryllium --counters Beryllium`.
- **OpenTelemetry**: set `Beryllium:Metrics:OtlpEndpoint` and the service pushes the `Beryllium` and `System.Runtime`
  meters to an OTLP endpoint, such as an OpenTelemetry Collector, which can forward them to Prometheus, Azure Monitor and others.

| Setting | Default | Meaning |
|---|---|---|
| `Metrics:OtlpEndpoint` | empty (no export) | e.g. `http://collector:4317` for gRPC, or `http://collector:4318` for HTTP (`/v1/metrics` is added when the URL has no path) |
| `Metrics:OtlpProtocol` | `Grpc` | `Grpc` or `HttpProtobuf` |
| `Metrics:ExportIntervalSeconds` | `60` | how often metrics are pushed, 1 to 86400 |

Headers such as an API key go in the standard `OTEL_EXPORTER_OTLP_HEADERS` environment variable of the service, not in
the settings file. A malformed endpoint, an unknown protocol or an interval out of range stops the service at startup
with the other settings problems. A push that fails (collector unreachable, export refused) is logged as an
`OpenTelemetry:` warning or error, the same problem at most once every 10 minutes with the number of repeats. Windows Performance Monitor does not show .NET
metrics; use dotnet-counters on the server, or the collector's backend for charts and alerts.

Alerts worth setting: `stream.connected` = 0 for more than a few minutes; `stream.idle` above what is normal for the
directory; `spool.pending` growing for a filter (its handler or the system it talks to is down or slow); `spool.poison`, `handler.dropped`, `writeback.refused` or `writeback.records` with outcome `failed` above 0;
the `delivery.lag` 95th percentile above what the handlers' systems expect.

## Install as a Windows service (elevated PowerShell)

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o C:\Services\Beryllium
New-Service -Name Beryllium -BinaryPathName "C:\Services\Beryllium\Beryllium.exe" `
  -DisplayName "eDirectory Change Monitor" -StartupType Automatic
Start-Service Beryllium
```

Publish each handler assembly into its own folder under `C:\Services\Beryllium\Handlers` (see *Handler assemblies*),
e.g. `dotnet publish -c Release -o C:\Services\Beryllium\Handlers\Acme.Handlers` in the handler's project. A new
release of Beryllium leaves that folder alone, since `dotnet publish` only adds and replaces files.

Create the server settings file `C:\Services\config\appsettings.json` (copy the repository's `config\appsettings.json` as a start) with this server's values, and let only administrators, SYSTEM and the service read it:

```powershell
New-Item -ItemType Directory -Force C:\Services\config
Copy-Item config\appsettings.json C:\Services\config\appsettings.json
icacls.exe C:\Services\config\appsettings.json /inheritance:r /grant "Administrators:F" "SYSTEM:F" "NT SERVICE\Beryllium:R"
```

Run it under a dedicated service account. It needs write access to the log folder (`C:\Services\Beryllium\logs`) and creates `%ProgramData%\Beryllium\PendingEvents` (see *Pending events*). Grant the log folder, for example:

```powershell
New-Item -ItemType Directory -Force C:\Services\Beryllium\logs, C:\ProgramData\Beryllium\PendingEvents
icacls.exe C:\Services\Beryllium\logs /grant "NT SERVICE\Beryllium:(OI)(CI)M"
icacls.exe C:\ProgramData\Beryllium\PendingEvents /grant "NT SERVICE\Beryllium:(OI)(CI)M"
```

Restrict `PendingEvents` to SYSTEM, Administrators and the service account (it holds attribute values), e.g. `icacls.exe C:\ProgramData\Beryllium\PendingEvents /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "NT SERVICE\Beryllium:(OI)(CI)M"`. A folder left by a console run under your own account is fixed the same way.
