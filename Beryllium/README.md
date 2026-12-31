# Beryllium

A .NET 10 Windows service that watches NetIQ/OpenText eDirectory and reports object and attribute changes. It implements event capture option **EC-1** from the PROVEN functional specification (section 4.1).

## How it works

- **eDirectory LDAP Event Services**: the service sends the Monitor Events extended operation (`2.16.840.1.113719.1.27.100.79`). eDirectory then streams every create, delete, rename, move, add-value, delete-value, remove-attribute and password-change event as intermediate responses (`…100.81`).
- **LDAP library**: all LDAP traffic uses the managed `Novell.Directory.Ldap.NETStandard` library. `System.DirectoryServices.Protocols` (wldap32) is not used, because it cannot receive the stream of intermediate responses that Monitor Events produces. Connections, TLS, certificate checks and binding are in `Ldap/LdapConnectionFactory.cs`; the event stream is in `Ldap/EdirEventStream.cs` and its notification decoder in `Ldap/EdirEvents.cs`. This departs from assumption A-06 in the PROVEN spec, which names `System.DirectoryServices.Protocols`.
- **Scoping**: events are server-wide. Each entry in `Beryllium:Drivers` keeps only events for entries under its `Filter:BaseDn` (per `Filter:Scope`; for a rename or move, the old or the new DN), of the classes in `Filter:ObjectClass`, on the attributes in `Filter:Attributes`, of the types in `ChangeTypes`. All of these are matched on what the event itself carries, by the event reader; the directory is not searched. When every driver has an `ObjectClass`, an event that names a class none of them lists is skipped first, before anything else is matched (it is still in the `Debug` log); one driver without `ObjectClass` turns this off, since it takes every class.
- **Object classes**: `"ObjectClass": [ "inetOrgPerson" ]` in a driver's `Filter` keeps events of entries with one of these classes; empty or left out keeps every class. An event names one class, the entry's own (structural) class by its LDAP name, compared case-insensitively. Superclasses do not match: a user of class `inetOrgPerson` is not matched by `Person`, so list every class wanted. **New entries**: eDirectory leaves the class empty in an entry's `CreateEntry` and in the `AddValue` events of the values it was created with, and names it in the events that follow at once. For a driver with `ObjectClass` these first events are held in memory until an event of the entry names its class, then delivered in order (with that class) or dropped. They follow the entry through a rename or move in between, even one the driver does not report. If no event names the class within 5 seconds of the last one held, or the event stream closes first (also when the service stops), they are delivered whatever the class is, with a warning in the log for each driver, rather than lose a creation. The same happens early to the entries waiting longest when more than 10,000 events are held. A crash during the hold loses them. Drivers without `ObjectClass` get them at once. **Password changes name no class**: a `ChangePassword` event does not carry one, so a driver with `ObjectClass` reports no password changes; to get them, use a driver without `ObjectClass` (e.g. with `"ChangeTypes": "PasswordChange"`), which gets those of every entry under its `BaseDn`. The same goes for any other event that has no class field. The service refuses to start if `ObjectClass` is one value instead of a list, if a name in it is blank or begins or ends with spaces, or if the driver's `ChangeTypes` is `PasswordChange` alone, since the driver would then report every class, or nothing. `Attributes` is checked the same way: one value instead of a list would report every attribute.
- **Values removed by a delete or move**: a delete sends `DeleteEntry` followed by a `DeleteValue` for every value; those are not reported as separate `Modify` changes. A move sends the same on the old DN after its `MoveSourceEntry`, although the entry keeps its values, and those are skipped the same way. Once the event reader has seen an entry's `DeleteEntry`, a `DeleteValue` on it is taken as part of the delete when it is received within 2 seconds of the delete or of the last such `DeleteValue`, unless something shows the entry exists again first (a create, a rename or move onto the DN, a value added). The reader sees every event of the stream, also those no driver takes, so a driver that takes no adds (or watches other attributes) still notices the entry was created again. `DeleteAttribute` (a modify that removes all values of a live entry) is always reported. Every other event is reported as it came, also when the entry has been deleted, renamed or moved since.
- **One change per event**: every eDirectory event is reported as it arrives, as one `DirectoryChangeEvent`. Nothing is grouped or held back; the only state kept is the queue of events not handled yet (see *Pending events*).
  - `ChangeType`: `CreateEntry` → `Add`, `DeleteEntry` → `Delete`, `RenameEntry` and `MoveSourceEntry` → `ModDn` (with `PreviousDn`), `AddValue`/`DeleteValue`/`DeleteAttribute` → `Modify`, `ChangePassword` → `PasswordChange`, any other configured type → `Other`. `MoveDestEntry` is skipped, because the `MoveSourceEntry` that follows names both DNs.
  - `AttributeChanges` holds at most one entry: the attribute and the single value the event carries (`Added` or `Removed`; `Removed` with no value means the whole attribute was removed). There are no old values: one LDAP operation produces several changes, for example a replace gives `Removed` per old value, `Removed` for the attribute and `Added` per new value.
  - The change also carries `FilterName` (the `Name` of the driver that reports it, in `Beryllium:Drivers`; called `SearchName` before, so handlers built against the older `Beryllium.API` must be rebuilt), `DeliveryId` (unique per driver, kept across replays), `EventType`, `EventId` (DS timestamp `seconds.replica.event`, not unique), `EventTime`, `Perpetrator`, `ObjectClass`, `Syntax` and `Replayed`. `DetectedAt` is when the service received the event, not when the handler runs.
- **Password changes**: reported from the `ChangePassword` event as `PasswordChange`, without values. Value events on `PasswordAttributes` are never reported. The defaults include `privateKey` and `publicKey`, because that is where an LDAP password change shows up on eDirectory. Everywhere (stream events, records a handler returns, entries it reads, and `PasswordAttributes` itself), a name matches case-insensitively, with or without options (`userPassword;binary`, also with spaces before the `;`), and `userPassword` also by its OID, `2.5.4.35`. A name in `PasswordAttributes` that is blank (or only an option such as `;binary`) or begins or ends with spaces stops the service at startup, since it would match nothing.
- **Pending events**: with `PersistPendingEvents` (on by default), every event a driver takes is committed to disk before it is queued for delivery, and deleted once the handler has returned; other events are never written. Events still queued when the service stops or crashes are therefore handled after the next start, before any new event and without waiting for eDirectory to be reachable, with `Replayed = true` (also set when a pause of the handlers interrupted the event's handling, see *Updating handlers without a restart*; a crash loses those read in the last moments and not committed yet). A reconnect does not touch the delivery workers: they run from startup to shutdown, so a handler call under way, a retry wait or a write-back retry goes on while the stream reconnects, and the events queued behind it are handled once, in order. Delivery is **at least once**: if the service stops while a handler is running, that event is handled again, so handlers should cope with repeats (`DeliveryId` identifies an event; `EventId` is not unique). A stop during the write-back of the records a handler returned does not call the handler again (see *Write-back*). A handler that throws does not get the event again. A handler whose system was down for hours still gets changes to entries deleted or renamed since. Events are kept in one SQLite database, `pending.db` in `PendingEventsDirectory` (default `%ProgramData%\Beryllium\PendingEvents`; environment variables are expanded), in WAL mode with full sync: table `events` holds each driver's queued events in order, `poison_events` the ones set aside, and `progress` how many of an event's write-back records are done. One writer thread commits whatever is queued in one transaction, so a burst costs one flush rather than one per event; an event is queued for delivery only once its batch is committed (the event reader goes on meanwhile), while deleting a handled event is not waited for (if the deletion is lost in a crash, the event is handled again). The database holds DNs and attribute values (never password attributes), so when the service creates the folder, only SYSTEM, Administrators and the account that created it can open it. An existing folder keeps its permissions: if it was created by a console run under another account, the service can't write it and refuses to start, naming the folder and the `icacls` command to fix it (see the install steps). The folder is locked while in use, so a second Beryllium process (a console run next to the service) refuses to start instead of replaying or deleting the service's events; give it its own `PendingEventsDirectory`. Driver names must be unique, since events are stored under them. An event that cannot be read back is moved to `poison_events` and logged; events of a driver that is no longer configured stay in the database, are logged at startup and are not handled. A database that cannot be opened (damaged) stops the service with a message; move it aside to start with an empty one. `Beryllium.exe --pending` lists the pending and set-aside events per driver, also while the service runs; it opens `pending.db` read-only, so it changes none of the service's files. It takes no arguments and refuses any. If the disk cannot be written, events are kept in memory only and an error is logged until writing works again.
- **Gaps**: eDirectory cannot replay events, so changes made while no stream is open (service stopped, connection lost, reconnect back-off) are **not reported**. After a reconnect the service logs a warning with the period that was missed. There is no baseline or resync.
- **Worker threads and one handler per driver**: the event reader maps each event once and hands it to the delivery worker of every driver that takes it. Each driver has one worker by default; a worker is an asynchronous loop on the thread pool (named after its driver in logs) with its own queue and no LDAP connection, so drivers run in parallel and a slow handler only delays its own driver. With one worker, a driver's changes are handled one at a time in event order; across drivers there is no ordering.
- **More workers per driver**: set a driver's `"Workers": 4` (1 to 32) to handle different entries in parallel. Each event goes to a worker (`<name> #2`, ...) chosen by its entry's DN, so changes to one entry are still handled one at a time and in event order; changes to different entries are not ordered against each other. A rename or move goes to the worker of the new DN, where the entry's later changes go too; changes still queued under the old DN may be sent alongside it. Events replayed after a restart go to the same worker as before. The driver's handler is shared, so with `Workers` above 1 it gets up to that many calls at once (never two for the same entry). When the handler reports a transient failure, the workers of a driver wait together: after a failure none of them calls the handler until the wait is over, then one hands over a probe, and the others go on once it gets through (see **Retries**). The service refuses to start if `Workers` is outside 1 to 32. When a session ends on its own, the delivery workers are not stopped. Stopping the service cancels them at once, without waiting on retries, and leaves in-flight and queued events on disk (with `PersistPendingEvents` off they are dropped, with a warning naming how many); if a handler ignores cancellation, shutdown waits up to 10 seconds for it, and 5 more for its disposal, which waits for the call to end (the host allows 25 seconds in all). A handler that ignores cancellation never holds up a reconnect, for its driver or any other. Should a worker itself fail (not its handler, whose errors are logged per event), it logs the error and goes on with its next event after a pause (1 s, doubling up to a minute while failures repeat); the event it failed on stays on disk and is handed over again at the next start.
- **Loopback prevention**: `Beryllium:WriterAccount` (`{ "User": "<dn>", "Password": "…" }`) is the one account Beryllium writes back as (see *Write-back*). Changes whose perpetrator is that DN are reported to no driver (compared case-insensitively, ignoring spaces around `,` and `=`), so no handler reacts to writes made on any handler's behalf. They are dropped on the reader side, before they are queued or saved, and logged at `Debug`. Without a `Password` the account only marks changes to skip; without a `WriterAccount` nothing is skipped and nothing is written back. Changes made by other tools under that account are not reported either, so give Beryllium an account of its own. The service refuses to start if its user is not an LDAP DN. Verified live by the loopback integration test: two drivers watch a temporary container; a change by the monitor's account (`Beryllium:Credentials`) reaches both, a change by the `WriterAccount` reaches neither.
- **Handlers**: every driver names the .NET class that handles its changes: `HandlerAssembly` is the full path of its `.dll` file and `HandlerClass` its full name (see *Handler assemblies*). Both are required; the service refuses to start without them, or if the file or the class cannot be used. Each driver gets its own handler object, created when the service starts and kept until it stops, across reconnects, or until the handlers are paused (see *Updating handlers without a restart*). Every change is written to the log file (and to the console in a console run) before the handler gets it, as a `DirectoryChangeEvent`, and to the driver's own trace file if it has one (`TraceFile`, see *Logging*).
- **Retries**: a handler that throws `Beryllium.API.TransientHandlerException` (the system it talks to is down or busy) gets the same event again after 1 s, doubling up to `Handlers:MaxRetryDelaySeconds` (300), each wait randomized by ±25 % so drivers sharing a system do not retry in step, or after the exception's `RetryAfter` (plus up to 25 %, never earlier), until it succeeds. Calls already under way when the wait starts do not double it, but a longer `RetryAfter` from one of them makes it longer. The wait is per driver, not per worker: while it runs none of the driver's workers calls the handler, so a system that is coming back is not hit by every worker at once. When the wait is over, one worker hands its event over as a probe: another transient failure starts a wait twice as long, while any other outcome (success, or any other exception) lets all workers go on and resets the wait to 1 s; the driver's later events wait (with more than one worker, only those on the same worker), keeping the order, and stay in `pending.db`. Any other exception is logged as an error and the event is dropped: it is not handed over again, unless the call was being cancelled (a stop of the service, a pause of the handlers); then it counts as interrupted. Since delivery is at least once (a stop or crash during a retry hands the event over again later), a handler should ignore a `DeliveryId` it has seen.

## eDirectory prerequisites

- The bind account needs rights to monitor events. In practice that means an administrator, or an account with Supervisor rights to the server object. It also needs Browse rights on the entries and Read/Compare rights on the monitored attributes.
- The LDAP Server object limits the event load. Check the monitor-events setting there if the stream is refused.
- Events are raised only for the partitions held by the server you connect to. Point `Host` at a server that holds replicas of every monitored container.
- LDAPS (636): the eDirectory CA must be trusted in the Windows **Local Machine** store. If it isn't, set `TrustedCertificateThumbprint`.

## What was verified against eDirectory 9 (xiam.local, 2026-12-06)

- **Notification layout**: the data element is a constructed `[APPLICATION n]` element (`0x60|n`) that holds the fields directly. It is not an OCTET STRING, as Novell's source suggests.
- **Value events**: two undocumented fields follow the verb, an INTEGER and a 6-byte OCTET STRING. They are ignored.
- **Names and types**: DNs are LDAP DNs, the class is the LDAP class name (`Person`, `inetOrgPerson`; one name, which a driver's `ObjectClass` is matched on; empty, not missing, in the first events of a new entry), and the syntax is the LDAP syntax OID.
- **A creation** (verified 2026-12-22 with an `organizationalRole`, a `groupOfNames` and an `inetOrgPerson`): `CreateEntry`, then an `AddValue` for each value the entry was created with, all with an empty class; then `DeleteValue` and `AddValue` on `cn` and `AddValue` on `GUID`, which name the class, as do later events. `RenameEntry`, `MoveSourceEntry`, `MoveDestEntry` and `DeleteEntry` name it too. In the middle of a move, one `AddValue` on `cn` of the new DN named the class `Unknown`; a driver with `ObjectClass` does not take that event, and it does not count as naming a new entry's class.
- **Values (OI-01)**: values are LDAP string representations. Seen so far for Generalized Time (`20261206214631Z`) and Telephone Number (`+372 0000 0000`).
- **An LDAP replace** arrives as `DeleteValue` for each old value, then `DeleteAttribute` (no value), then `AddValue` for each new value. On an empty attribute there is no `DeleteValue`. A delete arrives as `DeleteValue` plus `DeleteAttribute`. Each is reported as its own change.
- **Removing an attribute the entry does not have** (verified by the delete-attribute integration test, 2026-12-27): an LDAP delete is refused with 16 (`noSuchAttribute`). An LDAP replace without values is accepted, alone and together with other changes in one modify, and it also removes an attribute that has values. That is why `DeleteAttribute` of `NullDriverBase`'s `SourceChanges` is written as a replace.
- **Timestamps**: `DeleteValue`, `RenameEntry` and `MoveSourceEntry` carry the timestamp of the value or entry being changed (when it was created), not of the change. `EventTime` is that raw timestamp. `ChangeTime` is the time to use: `EventTime` for other events, and `DetectedAt` (when the service received the event) for these three. The log shows `ChangeTime`.
- **Background noise**: logins make the server object (`cn=<server>-nds,…`) update `loginTime`, `lastLoginTime` and `modifiersName` on the account. Those attributes, and `modifyTimestamp`, are ignored by default; if you set `IgnoredAttributes`, include them.
- **End to end**: setting and clearing `telephoneNumber` on a user under `ou=users,o=org` is reported live as `AddValue`, then `DeleteValue` and `DeleteAttribute` changes, each with its value and perpetrator.

- **Rename** (verified by the rename/move integration test): `DeleteValue` of the old RDN value, `AddValue` of the new one, then `RenameEntry` with `entry` = old DN and `newDN` = the full new DN. Reported as `ModDn` from `RenameEntry`, plus the two `Modify` changes on the RDN attribute.
- **Move** (verified): `MoveDestEntry` comes **first**, with `entry` = new DN and no `newDN`, followed by value events re-adding the entry's values at the new DN. `MoveSourceEntry` comes last, with `entry` = old DN and `newDN` = full new DN. Reported as one `ModDn` from `MoveSourceEntry`; the re-added values are reported as `Modify` changes on the new DN.
- **Create**: `CreateEntry` then `AddValue` for every value, including operational ones such as `GUID` and `creatorsName`. **Delete**: `DeleteEntry` then `DeleteValue` for every value. Internal `Obituary` values also appear during rename, move and delete.
- **Password change** (verified by the password integration test): an LDAP `userPassword` replace produces a `ChangePassword` event plus `DeleteValue`/`AddValue` on `privateKey` and `publicKey`, with no event on `userPassword`. `ChangePassword` uses the general event format, not the entry format: `[1]` time, `[2]` milliseconds, `[3]` verb, `[4]` process, `[5]` perpetrator, `[7]` values (container DN, entry DN, an integer and 6 bytes). Its timestamp has no replica or event counter (`seconds.0.0`), and it does not name the entry's class. Events the decoder does not understand are logged at `Debug` with their event type, data type and length, and with their raw bytes only when their data type holds no values: value and general event data, bindery and debug data, and data whose header cannot be read may hold a password attribute's value, so their bytes are never logged (also not in the warning for a notification that cannot be decoded at all).
- **Write-back** (verified by the write-back integration test, 2026-12-19): add, modify (replace and multi-valued add), rename with `DeleteOldRdn` (the old RDN value is gone afterwards), UTF-8 values and delete, all over one pooled connection. A modify of a missing entry answers 32 with `NDS error: no such entry (-601)`, and the records after it are still applied. eDirectory keeps telephone numbers as given.
- **Reading entries** (verified by the directory-reader integration test, 2026-12-20): when the `CreateEntry` change of a new user is handled, a read of the user already returns every attribute it was created with (`cn`, `sn`, `mail`, both `telephoneNumber` values). Reading all attributes (`*`) also returns `ACL`, but not `GUID`; `GUID`, named, comes as 16 bytes. `userPassword` is not returned. A malformed DN is refused by the server with 34 (invalid DN syntax), which the reader turns into `DirectoryReadException`.
- **ID policies** (verified by the ID-generator integration test, 2026-12-24, eDirectory 9.2.9): the server takes the attributes and the class in `schema/id-policy-schema.ldif` and entries of it directly under an organization. An update that was not first is refused: deleting a last ID that has changed with 16 (no such attribute), adding a second one with 19 (constraint violation). Two generators with connections of their own, asked for 40 IDs at once, issued each number of the range once; 20 of their updates lost to another caller's and were tried again.
- **groupMembership** (verified by the group-membership integration test, 2026-12-19): writing a user's `groupMembership` over LDAP does not change the group's `member`; each added value arrives as its own `AddValue` event, and a removed one as `DeleteValue` with the group's DN. Adding `member` back from a write-back works as a separate account (the `WriterAccount`) with no "value exists" conflict.

The `IntegrationTest` switches are in `appsettings.Development.json` (copied next to the test exe and read by the integration tests only; the service ignores the section, and outside Development does not load the file). Environment variables such as `IntegrationTest__Enabled=false` override them.

The rename/move, password, loopback, write-back, group-membership, directory-reader, delete-attribute and ID-generator tests create objects (the password test a throwaway user), so they need `IntegrationTest:CreateObjects=true` in addition to `IntegrationTest:Enabled`. Except for the new-user test, they work only inside a temporary `ou=beryllium-test-<id>` container under `IntegrationTest:TempParentDn` (default `o=org`) and delete it afterwards. The ID-generator test also needs the class from `schema/id-policy-schema.ldif` in the tree, and is skipped without it. The new-user test **leaves** what it creates: each run adds a user under `IntegrationTest:UsersDn` (default `ou=users,o=org`), named by the next ID of the policy `pid`; delete the users by hand (`cn=PID*`, their `description` says where they come from). After a move, eDirectory answers deletes with `Busy` (51) until it has finished the move in the background, so the tests retry. If a test crashes and leaves a container behind, run the tests with `IntegrationTest:CleanupLeftovers=true`: that deletes every `ou=beryllium-test-*` container directly under `TempParentDn`, and nothing else.

## Configure

Settings are read from two files, in this order:

1. `appsettings.json` next to `Beryllium.exe`: the shipped defaults, replaced by each new release.
2. `..\config\appsettings.json`, the **server settings file**: one folder up from `Beryllium.exe`, then `config`. With the install folder below that is `C:\Services\config\appsettings.json`. It is not part of the published package, so a new release never overwrites it. Put each server's own values here (`Host`, `Credentials`, `WriterAccount`, certificate settings, drivers' `HandlerAssembly`, ...). It is optional; the log says at startup whether it was found.

A setting in the server file overrides the same setting in `appsettings.json`; settings it leaves out keep their shipped value. User secrets (in Development), environment variables (`Beryllium__Host`) and command-line arguments (`--Beryllium:Host=...`) override both. Changes take effect when the service is restarted; those of a driver's handler also with `--resume` (see *Updating handlers without a restart*). During development `dotnet run` looks for the same file in a `config` folder at the root of the repository; none is there by default, and one you create must not be committed.

Lists merge by position, not by name, and a file cannot remove items of the one before it. So every list in the shipped `appsettings.json` is empty (`Drivers`, `EventTypes`, `PasswordAttributes`, `IgnoredAttributes`), and a list in the server file is used as it stands. Keep `Drivers` in that one file; environment variables can still override single values by index, like the passwords below. Drivers are numbered 0, 1, 2 and so on; a gap or a name instead of a number stops the service.

The drivers go in the server settings file, for example:

```json
"Beryllium": {
  "Host": "ldap.example.com",
  "Drivers": [
    {
      "Name": "users",
      "Filter": {
        "BaseDn": "ou=users,o=org",
        "Scope": "Subtree",
        "ObjectClass": [ "inetOrgPerson" ],
        "Attributes": [ "cn", "givenName", "sn", "mail", "telephoneNumber", "groupMembership", "loginDisabled" ]
      },
      "ChangeTypes": "Add, Delete, Modify, ModDn",
      "HandlerAssembly": "C:\\Services\\Beryllium\\Handlers\\Acme.Handlers\\Acme.Handlers.dll",
      "HandlerClass": "Acme.Handlers.UserHandler"
    },
    {
      "Name": "groups",
      "Filter": {
        "BaseDn": "ou=groups,o=org",
        "ObjectClass": [ "groupOfNames" ],
        "Attributes": [ "cn", "member" ]
      },
      "HandlerAssembly": "C:\\Services\\Beryllium\\Handlers\\Acme.Handlers\\Acme.Handlers.dll",
      "HandlerClass": "Acme.Handlers.GroupHandler"
    }
  ]
}
```

A key that is no setting stops the service at startup, anywhere under `Beryllium` or `FileLogging`: it would bind nothing, and a default would quietly be used in place of a misspelt one. So does a section or a list given as one value, or one value given as a list or section. Only a driver may have keys of its own, beside the ones here, for its handler to read.

`Name`, `Filter:BaseDn`, `HandlerAssembly` and `HandlerClass` are required. `Filter` takes only `BaseDn`, `Scope`, `ObjectClass` and `Attributes`: any other key in it, or one of these beside it, stops the service, since it would bind nothing and the driver would report other changes than meant. `Scope` is `Base`, `OneLevel` or `Subtree` (default), `ChangeTypes` one or more of `Add`, `Delete`, `Modify`, `ModDn`, `PasswordChange`, `Other` and `All` (default), and an empty or missing `ObjectClass` or `Attributes` takes every class or attribute. `Rest` names the web service the driver's handler calls, if it calls one, and its certificates (see *Calling a REST service*).

If another service installed in `C:\Services` (Rubidium, for example) also reads `C:\Services\config\appsettings.json`, both read the same file; their sections don't overlap, but each service account can read the other's settings.

These lists have a default when they are empty; a list you set replaces it:

| Setting | Default |
|---|---|
| `EventTypes` | `CreateEntry`, `DeleteEntry`, `RenameEntry`, `MoveSourceEntry`, `MoveDestEntry`, `AddValue`, `DeleteValue`, `DeleteAttribute`, `ChangePassword`; takes the names in `Ldap/EdirEvents.cs` or raw eDirectory event numbers |
| `PasswordAttributes` | `userPassword`, `nspmPassword`, `nspmDistributionPassword`, `privateKey`, `publicKey` |
| `IgnoredAttributes` | `modifyTimestamp`, `modifiersName`, `loginTime`, `lastLoginTime` |

The connection settings are checked at startup, and a value out of range stops the service with a message naming it:

| Setting | Default | Meaning |
|---|---|---|
| `Port` | `636` | LDAP port, 1 to 65535 |
| `ConnectTimeoutSeconds` | `30` | longest wait for each step of opening a connection (TCP connect, TLS, bind), 1 to 3600 |
| `KeepAliveSeconds` | `60` | interval of the root DSE read that checks the event connection is alive, 0 (off) to 86400 |
| `ReconnectDelaySeconds` | `5` | first wait before reconnecting after the event stream is lost, 1 to 86400; it doubles from there, each wait randomized by ±25 % (never above `MaxReconnectDelaySeconds`) so services that lost the same server do not all reconnect at once, and starts again from here after a session that ran over 5 minutes |
| `MaxReconnectDelaySeconds` | `300` | longest wait between reconnects, from `ReconnectDelaySeconds` to 86400 |

`TrustedCertificateThumbprint`, when set, must be a SHA-1 thumbprint: 40 hex digits, with or without spaces, `:` or `-`. With `UseSsl` and `UseStartTls` both off, an account with a password is refused, since it would be sent unencrypted (`AllowCleartextBind` allows it, for a lab only).

A driver's `Filter:BaseDn`, like an account's `User`, must be an LDAP DN (`ou=users,o=org`), not a dotted eDirectory name (`.OU=users.O=org`).

### Credentials

The account the monitor binds with (it needs administrative rights to monitor events) is `Beryllium:Credentials`. `Beryllium:WriterAccount` has the same form; it is the one account Beryllium writes back as (see *Write-back*), for all drivers, and its changes are reported to no driver (see *Loopback prevention*). Its `Password` is optional: without one the account only marks changes to skip. An account section takes only `User` and `Password`; any other key (a typo such as `"Dn"` or `"Pasword"`) stops the service, since it would bind nothing and leave the account anonymous, the writer account without its password (no write-back) or without its DN (no loopback prevention). So does an account given as one value instead of a section (`"WriterAccount": "cn=a1,o=sys"`). The form is:

```json
"Beryllium": {
  "Credentials": { "User": "cn=admin,ou=users,ou=administration,o=sys", "Password": "<output of Beryllium.exe --protect>" },
  "WriterAccount": { "User": "cn=a1,ou=accounts,ou=administration,o=sys", "Password": "<output of Beryllium.exe --protect>" },
  "Drivers": [
    { "Name": "users", ..., "Workers": 1 }
  ]
}
```

`Password` is never the password itself but a value from `Beryllium.exe --protect`, encrypted for a certificate: anyone with the certificate's public part can make a value, but only accounts allowed to use its private key can read it. Give that access to the service account only (SYSTEM and administrators can always get at the key). The service finds the certificate by itself, in `LocalMachine\My` (or `CurrentUser\My`, also when only that copy has the private key); its expiry doesn't matter for decrypting. A plain password, a damaged value, a value for a certificate that isn't installed, or a key the service account can't use stops the service at startup with a message saying which.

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

To replace the certificate, list both thumbprints in `Certificates` (a value made then decrypts with either, also where one of them is installed without a usable key), run `--protect` again for each password, and remove the old certificate once every value is new. `--protect` refuses an expired certificate. A value decrypts only where its certificate and private key are installed, so copying the settings file to another server does not give the passwords away; run `--protect` there for that server's certificate.

The values can also be set as environment variables, e.g. `Beryllium__Credentials__Password` or `Beryllium__WriterAccount__Password`, and a driver's settings by its position in `Drivers` (0 = first), e.g. `Beryllium__Drivers__0__HandlerAssembly`. Without `Beryllium:Credentials` the monitor binds anonymously, which eDirectory refuses for event monitoring.

For development, `appsettings.Development.json` holds the lab host, credentials and a certificate thumbprint in `CurrentUser\My` (no elevation needed to make one: use `-CertStoreLocation Cert:\CurrentUser\My` and skip the icacls step), and `--protect` reads it when `DOTNET_ENVIRONMENT=Development`. Those encrypted credentials decrypt only on the computer that has that certificate.

### Handler assemblies

A handler is a class in a .NET assembly (a `.dll`) that Beryllium loads at startup. A driver names it with two required
settings:

- `HandlerAssembly`: the full path of the `.dll` file, with drive (or `\\server\share`), folder and file name. A relative path is refused;
  environment variables are expanded. Keep the handler in a folder of its own with its dependencies (the output of
  `dotnet publish` for the handler project).
- `HandlerClass`: the full name of the class, with its namespace and in the same upper and lower case.

```json
"Beryllium": {
  "Handlers": { "MaxRetryDelaySeconds": 300 },
  "Drivers": [
    {
      "Name": "users",
      "Filter": {
        "BaseDn": "ou=users,o=org",
        "ObjectClass": [ "inetOrgPerson" ]
      },
      "HandlerAssembly": "C:\\Services\\Beryllium\\Handlers\\Acme.Handlers\\Acme.Handlers.dll",
      "HandlerClass": "Acme.Handlers.UserHandler",
      "Workers": 1,
      "Target": "https://idm.example/users"
    }
  ]
}
```

The assembly targets `net10.0-windows`, as `Beryllium.API`, which it references, does; its `Microsoft.Extensions.*`
packages are of the 10.0 line, like the service's. The class is public, not abstract, and
implements `Beryllium.API.IDirectoryChangeHandler`, itself or by deriving from `Beryllium.Drivers.NullDriverBase` (see *NullDriverBase* below). An assembly may have several handler classes, and drivers may share
one:

```csharp
namespace Acme.Handlers;

public sealed class UserHandler(IConfigurationSection settings, ILogger<UserHandler> logger) : IDirectoryChangeHandler
{
    public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken ct)
    {
        // Act on the change; return the changes for Beryllium to write back, or null.
        return null;
    }
}
```

- **Constructor**: Beryllium creates one instance per driver. Its constructor may take `ILogger<T>`, `ILoggerFactory`, `TimeProvider`,
  `IConfiguration` (all settings), `IDirectoryReader` (see *Reading entries*), `IIdGenerator` (see *Issuing IDs*) and `IConfigurationSection`: the driver's
  own section, `Beryllium:Drivers:<n>`, so a handler reads its own settings (like `Target` above) from the driver that
  uses it. Of the public constructors whose
  parameters the service can all give (or that have default values), the one with the most parameters is used, or the
  one marked `[ActivatorUtilitiesConstructor]`; other constructors, such as one for the handler's own tests, are
  ignored, also when their parameter types are not deployed. Other services of the host are not given. A constructor that throws stops the service with the error, when the monitor starts.
- **Calls**: with `Workers` above 1 the handler gets up to that many calls at once (never two for the same entry), so
  it must be thread-safe. Calls are cancelled when the service stops or the handlers are paused; a handler that ignores the token delays shutdown, and keeps its files locked.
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
- **Issuing IDs**: a handler that gives new entries a unique ID takes `IIdGenerator` (see *Issuing IDs* below).
- **Result**: a `HandlerResponse` of change records, applied as described in *Write-back*; `null` means nothing to write
  back. `TransientHandlerException` asks for the event again (see *Retries*); any other exception drops it, unless the call was being cancelled.
- **Disposal**: a handler that implements `IDisposable` or `IAsyncDisposable` is disposed when the service stops or the handlers are paused (not when the event stream reconnects). It is never disposed during a call: when a worker is still inside it, it is disposed when that call ends, and a stopping service waits only 5 more seconds for that.
- **Loading**: each assembly is loaded once, until the handlers are paused, in a load context of its own, so handlers can use their own versions of
  libraries: a library in the handler's folder is the handler's even when the service has its own copy, and only what
  the handler does not bring (the .NET framework) is the service's. `Beryllium.API` and the `Microsoft.Extensions.*`
  libraries the service has are always the service's, so the types match; a copy in the handler's folder is ignored,
  and a handler built against a newer version of one than the service has does not load (two copies would split
  `ILogger<T>` and `IConfiguration` into types that are not the service's). Loading runs the assembly's code with the service
  account's rights, so only name trusted assemblies and let only administrators write to their folders.
- **Checked at startup**: a driver without `HandlerAssembly` or `HandlerClass`, a path that is not a full path, an assembly that is missing or does
  not load, a class that is not in it, does not load (also one built against a newer `Beryllium.API` or `Microsoft.Extensions.*` than the service's) or is no handler, or a handler class with no constructor the service can call (it asks for something the service does not have, or two constructors tie) stops the service with a message naming the driver.

| Setting | Default | Meaning |
|---|---|---|
| `Handlers:MaxRetryDelaySeconds` | `300` | longest wait between retries of a transient failure (and of write-back), 1 to 86400 |

#### NullDriverBase

`Beryllium.Drivers.NullDriverBase` is a base class for handlers, optional. It is in an assembly of its own: reference the
project `Beryllium.Drivers` besides `Beryllium.API`, and deploy `Beryllium.Drivers.dll` in the handler's folder, where the build puts it.
The service has no copy, so handlers can use different versions. A handler overrides a method per event type, and gets a
`SourceChanges` to change eDirectory with, whose functions are named after the source operations of DirXML Script, instead
of building change records:

```csharp
public sealed class StaffHandler(IDirectoryReader reader) : NullDriverBase
{
    protected override async Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)
    {
        DirectoryEntry? user = await reader.ReadEntryAsync(change.Dn, ["givenName", "sn"], cancellationToken);
        if (user is null)
        {
            return;
        }

        source.SetAttribute("fullName", $"{user.GetString("givenName")} {user.GetString("sn")}")
            .AddAttribute("description", "New", "Not checked");
        source.Entry("cn=staff,ou=groups,o=org").AddAttribute("member", change.Dn);
        // The id is the same when the change is handled again after a restart, so there is one entry per new user.
        source.AddObject($"cn={change.DeliveryId},ou=welcome,o=org", "organizationalRole").SetAttribute("roleOccupant", change.Dn);
    }
}
```

| Method | Called when the entry |
|---|---|
| `OnAdd` | was created |
| `OnModify` | got or lost a value of an attribute |
| `OnDelete` | was deleted |
| `OnModDn` | was renamed or moved |
| `OnPasswordChange` | got another password |
| `OnOther` | had any other event of the driver's |

A method that is not overridden does nothing. `source` is the event's entry, `source.Entry(dn)` another one. Both have:

| Function | Effect |
|---|---|
| `AddAttribute(attribute, values)` | adds values |
| `SetAttribute(attribute, values)` | replaces all values with these |
| `DeleteAttributeValue(attribute, values)` | removes these values |
| `DeleteAttribute(attribute)` | removes the attribute |
| `RenameObject(newRdn)` | renames the entry and removes the old name |
| `MoveObject(newSuperior)`, `MoveObject(newSuperior, newRdn)` | moves the entry under another parent; with a new RDN also renames it, in one operation |
| `DeleteObject()` | deletes the entry |

`source` also has:

| Function | Effect |
|---|---|
| `AddObject(dn, objectClass)` | creates an entry, and returns it to be given attributes with `AddAttribute` and `SetAttribute` |
| `WriteBackRecord(record)` | writes a change record as it is |

Values are strings (written as UTF-8) or byte arrays: one, several, an array or a list, but at least one. An empty list is refused, so that
`SetAttribute` with values that happen to be missing does not remove the attribute. A null or blank DN is refused too.

- **When they write**: not at once. The calls are collected, and applied in their order after the event method is done, as described in
  *Write-back*. So a handler does not see whether a write succeeded, and a method that throws writes nothing.
- **Together or apart**: attribute changes to one entry that follow each other are one modify, which eDirectory applies all or none: one
  refused value (one that is already there, say) leaves out the others too. `WriteBackRecord` keeps a change apart.
- **Passwords**: set a password with `WriteBackRecord`, or beside `SetAttribute` only. Its record is not saved (see *Write-back*), so after a
  stop the handler runs again; an `AddAttribute` in the same modify, already done, then makes eDirectory refuse the new password too.
- **New entries** can get attributes until the event ends, also after other calls. They are created with all of them, where `AddObject` was called.
- **Rename and move**: `source`, or the object `Entry` returned, goes on with the new DN. Another object for the same entry does not hear of it.
- **`OnDelete`**: the entry is gone, so change only others; eDirectory refuses changes to the deleted one, which is logged.
- **Several events at once** (`Workers` above 1): each has its own `source`. Tasks of one event may use it at the same time, but the event method
  must await them: once it is done, every function throws `InvalidOperationException`.
- **Without the base class**: a handler that implements `IDirectoryChangeHandler` itself can make a `new SourceChanges(change.Dn)` per event and
  return its `Close()`.

##### Calling a REST service

A handler built on `NullDriverBase` calls a web service with `CallRestAsync(method, url, body, cancellationToken)`, or with
`CallRestAsync<T>(...)` to read the answer:

```csharp
public sealed class HrHandler(IConfigurationSection settings) : NullDriverBase(RestSettings.Read(settings))
{
    protected override async Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)
    {
        // The service recognises a repeated call by the id.
        Person? person = await CallRestAsync<Person>(HttpMethod.Post, "people", new { id = change.DeliveryId, dn = change.Dn }, cancellationToken);
        if (person is not null)
        {
            source.SetAttribute("employeeNumber", person.Number);
        }
    }

    private sealed record Person(string Number);
}
```

The service's address and the certificates are in the section `Rest` of the driver, which `RestSettings.Read` takes them from:

```json
"Drivers": [
  {
    "Name": "users",
    ...,
    "Rest": {
      "Target": "https://hr.example/api/",
      "ClientCertificateThumbprint": "<thumbprint>",
      "TrustedCertificateThumbprint": ""
    }
  }
]
```

| Setting | Meaning |
|---|---|
| `Target` | required; the address the url of each call is added to, also a url that starts with `/`. It has no user name, password or query, which .NET would not send. `http://` is allowed only without certificates |
| `ClientCertificateThumbprint` | the certificate Beryllium logs in to the service with (mutual TLS); empty shows none |
| `TrustedCertificateThumbprint` | the only certificate the service may have; empty accepts one that Windows trusts for the address |

- **Client certificate**: install it with its private key in `LocalMachine\My` and give the service account read access to the key, as for
  the certificate of the passwords (see above; in certlm.msc: *All Tasks → Manage Private Keys*). `CurrentUser\My` is searched next. It must be meant for client
  authentication, and the service must trust its issuer. A renewed certificate has another thumbprint: change the setting, and pause and resume the handlers.
- **Whole addresses**: a call can also name a whole address instead, such as a link from an answer. With a certificate set, an `http://` one is
  refused and nothing is sent, since no certificate would be shown or checked; unless the handler catches the `InvalidOperationException`, the event is dropped.
- **Checked at startup** and by a resume: a missing or wrong address, a thumbprint that is not one and an unknown name in `Rest` stop the service with a message
  naming the setting, whatever the handler does with the section. So does `RestSettings.Read` for a client certificate that is not installed or whose private key the account cannot use.
- **A refused certificate**, the service's or Beryllium's, also an expired one, counts as a service that cannot be reached: the event is tried again until it
  works, and the log has the reason. But some services accept the connection and then answer 400 or 403, which drops the event like any such status.

- **Body and answer** are JSON, with property names in camel case. A null body sends none; an answer without a body gives null, and one that is
  not the JSON expected throws `JsonException`, which drops the event.
- **Tried again later**: a service that cannot be reached, gives no answer in time (100 seconds, unless `CreateHttpClient` sets
  another `Timeout`) or answers 408, 429, 502, 503 or 504 throws `TransientHandlerException`, with the service's `Retry-After` (see *Retries*). The
  service may have done its work before a timeout, so it can get the same call twice.
- **Any other status** that is not a success throws `HttpRequestException` with the `StatusCode`, which a handler can catch (a 404 for something
  already deleted, say); otherwise the event is logged and dropped. This includes redirects, which are not followed, since a POST would arrive
  as a GET without its body and seem to succeed: give the address the service really has. It also includes 500: many services give it for a request that they
  fail on every time, which would hold up the driver for good. For one that answers 500 during outages, catch it and throw `TransientHandlerException`.
- **Logged** are the method, the address without its user name, password and query, and the status, never the bodies.
- **More settings**, such as the `Timeout` or another login, go on the client in an override of `CreateHttpClient`. Read them in the constructor: `CreateHttpClient` runs only at the first call, where a wrong one would
  drop every event, while one refused by the constructor stops the start of the service.
- **One client** per handler is shared by its workers and disposed with it. A handler ends what it started itself in
  `DisposeHandlerAsync` (or `Dispose`).

### Updating handlers without a restart

eDirectory cannot replay events, so stopping the service to replace a handler loses the changes made meanwhile. Pause the
handlers instead: the service goes on receiving and queuing changes, but lets go of the handler files. In an elevated
PowerShell on the server:

```powershell
C:\Services\Beryllium\Beryllium.exe --pause
```

Replace the files of the handlers, and change their settings in the server settings file if need be. Then:

```powershell
C:\Services\Beryllium\Beryllium.exe --resume
```

- **Pause**: no handler gets a new call. Calls under way, retry waits and write-backs are cancelled, as when the service stops,
  and have 10 seconds to end; the handlers are disposed and their assemblies unloaded. The command lists every assembly as
  unloaded (its files can be replaced) or still loaded. `--pause` again changes nothing and looks again.
- **While paused**: changes are saved in `pending.db` and queued as usual (also in memory, so do not leave the handlers
  paused for days). The event a call was cancelled for is handed over again after the resume, first, with the same
  `DeliveryId` and `Replayed = true`; a write-back whose records were saved goes on where it was, without calling the
  handler. With `PersistPendingEvents` off nothing is lost either, unless the service stops.
- **Resume**: reads all settings again and checks them as at startup. If anything is wrong, or a handler's constructor throws,
  the command lists the problems, and the service stays paused. What the attempt loaded is unloaded again, and any file still locked is named. Correct it and run `--resume` again.
- **What a resume applies**: `HandlerAssembly`, `HandlerClass`, `Rest`, the handler's own settings in the driver's section, and
  settings outside the `Beryllium` and `FileLogging` sections, which a handler may read through `IConfiguration`. Drivers are
  found by `Name`, so their order may change; a driver that is running but no longer in the settings refuses the resume. Every
  other changed setting is named and waits for a restart of the service (not `Encryption`, which only `--protect` reads).
- **Still loaded**: .NET unloads an assembly only when nothing uses it any more. A handler that leaves a timer, a thread, a call
  or a subscription to a static event behind keeps its files locked, so end those in `Dispose`. Caches of .NET and of
  libraries can keep a handler's types too. `JsonSerializer`'s is emptied by the pause; the one of `TypeDescriptor` is not, and
  a handler gets into it with an enum of its own: by `TypeDescriptor.GetConverter`, or by binding settings to a class with an
  enum property (`section.Get<MySettings>()`). Read such a setting as a string and use `Enum.Parse`. Run `--pause` again after a moment; if the assembly is still loaded, publish the new version to
  another folder and set `HandlerAssembly` to it. The old copy stays in memory until the service is restarted, and every pause until then names it and exits with 1.
- **A restart ends the pause**: it is not remembered, so the service then loads the handlers its settings name.
- **New drivers**: a driver added to the settings does not run until a restart, but a resume checks its handler too, which
  locks that file until the next pause.
- **Never unloaded**: a handler with a mixed (C++/CLI) library in its folder. .NET refuses to load such a library in a way that
  can be unloaded, so the pause names the library, and a new version always needs another folder.
- **Handlers that hang**: the constructors of the new handlers have 30 seconds together. If one takes longer the resume is
  refused and names its driver.
- **Who may**: administrators, SYSTEM and the account the service runs as. The commands reach the service over a named pipe
  whose name comes from `PendingEventsDirectory`, which they read from the settings files like `--pending`: they do not see one
  given on the service's own command line, nor find a service started with another folder. If another process has taken the
  pipe's name, the command refuses its answer and names the account; the service takes the name once it is free.
- **Exit codes**: 0 done; 1 paused, but an assembly is still loaded or a call goes on; 2 refused, no service found, or no access.

### Issuing IDs

A handler that takes `IIdGenerator` gets unique IDs for the entries it changes, as NetIQ's ID Provider driver would issue
them: `NextIdAsync("wfid", ct)` returns `WFID10000042`. The handler writes the ID with the records it returns:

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

**The policies** are entries directly under `IdPolicies:ContainerDn`; `wfid` is `cn=wfid,o=Beryllium`. They have a class of
Beryllium's own, `berylliumIdPolicy`, because NetIQ's class can only be created under an Identity Manager driver or driver
set, and attributes of its own, so Identity Manager's schema is not needed. To set them up:

1. Apply `schema/id-policy-schema.ldif` once per tree. It adds the attributes and the class.
2. Create the container and the policies; `schema/id-policy-example.ldif` has `o=Beryllium` and the sample policies of NetIQ's driver, `pid`, `wfid` and `woid`.
3. Give the `WriterAccount` the rights to read all attributes of the policies and to write their `beryl-idPolLastID`. eDirectory leaves out what an
   account may not read, so a prefix, fill flag or list it cannot see counts as not set, and IDs are issued without it.
4. Make sure the option `ldapPermissiveModify` is off on the LDAP Server object (see below).

| Attribute | Meaning |
|---|---|
| `beryl-idPolMin`, `beryl-idPolMax` | first and last number, 0 to 2147483647 |
| `beryl-idPolLastID` | last number issued, without the prefix; written by Beryllium. Leave it out for a new policy; to go on from numbers in use, set it to the highest of them |
| `beryl-idPolPrefix` | text before the number; optional |
| `beryl-idPolFill` | `TRUE`: leading zeros to the length of the maximum (not counting the prefix) |
| `beryl-idPolArea` | numbers and ranges to leave out, such as `10,100,5000-10000`; optional |
| `beryl-idPolAreaEI` | `TRUE`: `beryl-idPolArea` lists the only numbers to issue |

**No ID is issued twice.** The number is recorded in the policy before the handler gets it, by a modify that deletes the
last ID that was read and adds the new one. If another worker or service was first, that fails and the policy is read again after a short wait. This needs two things:

- **One server.** `Host` must name one eDirectory server, not a load balancer or a DNS name for several, and be the same for every service that
  issues from a policy: replicas synchronise with a delay, so two servers could each accept the same number. Before you point `Host` at another
  server, let the replicas synchronise.
- **`ldapPermissiveModify` off.** With it on, the server takes deleting a value that is gone for done instead of refusing it, and two callers could get the same ID.
  The service checks this before the first ID it issues after a start, and on such a server issues none; the changes wait. Turning the option on while the service runs is not noticed.

Let nothing else update a policy. To take over from NetIQ's driver, stop it, then copy its policy's values: the attributes have the same names with `DirXML-` for `beryl-`. Beryllium does not check whether some entry already has an ID.

**Some numbers are skipped**: when the handler fails after it got an ID, when the server's answer to the update is lost, or when a change
is handed over again and gets another ID. So check first whether the entry has one, as above, and ask for the ID last.

**Errors**: a directory that is down or busy, a refused bind and a policy without numbers left throw `TransientHandlerException`. The change, and the
driver's others with it, waits until an ID can be issued: for a used-up policy, until someone raises `beryl-idPolMax`. `ldapPermissiveModify` does the same until it is turned off. So does losing the number to other callers 50 times in a row. A policy that is missing, that the account has
no rights to, or that has unusable values throws `IdPolicyException`, which drops the change if the handler lets it go.

| Setting | Default | Meaning |
|---|---|---|
| `IdPolicies:ContainerDn` | `o=Beryllium` | the entry the policies are directly under. Without it, or without the `WriterAccount`'s password, a handler that takes `IIdGenerator` stops the service at startup |

### Write-back

A handler can return changes for Beryllium to make in eDirectory: a `HandlerResponse` of change records, which
`HandleAsync` returns (a `SourceChanges` builds them, see *NullDriverBase*). Beryllium applies them in order, bound as `Beryllium:WriterAccount`, which
therefore needs a `Password`; it is the same account for every driver. Changes it makes are reported to no driver
(*Loopback prevention*), not even to other drivers: one driver's write-back does not reach another driver's handler.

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
- **Server down**: when eDirectory is unreachable or busy, or does not answer an operation within
  `Pool:OperationTimeoutSeconds`, Beryllium tries again from the first record not yet applied,
  waiting 1 s, doubling up to `Handlers:MaxRetryDelaySeconds`, randomized by ±25 %, for as long as it takes; the event stays
  pending and the driver's later events (on the same worker) wait, so order is kept. A record whose answer was lost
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
  (`AttributeModification.Replace` rather than `Add`). A pause of the handlers counts as a restart here. Without either,
  nothing that happens while writing back makes Beryllium call the handler again.
- **Bind refused**: when eDirectory refuses the bind as the `WriterAccount` (wrong or expired password, account
  locked), it is not tried again: the records not yet applied count as failed, an error names the account, and the
  event is done. For `Pool:BindPauseSeconds` after that, write-back does not bind at all (responses of every driver
  fail at once with the same error), so retries from every worker cannot trip intruder detection and lock the account.
  Until a bind has worked (at startup, again after a refusal, and once every connection has been closed as idle, since
  the password may have expired meanwhile), write-backs bind one at a time, so when the first
  responses of many workers arrive together with a wrong password, eDirectory sees one failed bind, not one per worker.
- **Refused by eDirectory**: any other LDAP error (no rights, schema violation, no such object, ...) is logged as an error
  with the record's number, DN, change type and the server's message, e.g. "record 3 (cn=jane,ou=users,o=org, modify)", and counted as failed. The records after it
  are still applied, each on its own, so a record that depends on a failed one (a change to an entry whose add failed)
  fails as well and is logged too. The event is done when every record is applied or failed.

Connections of the `WriterAccount` are kept in one pool shared by all drivers, so a write-back does not open, secure
and bind a connection each time. Handlers' reads (`IDirectoryReader`) and IDs (`IIdGenerator`) use the same connections. The pool has at most as many connections as all drivers together have `Workers`, up
to `MaxConnections`. eDirectory, firewalls and load balancers
drop idle connections without telling the client, so a connection idle for `ValidateAfterSeconds` is checked with a root
DSE read before it is used, and one idle for `IdleTimeoutSeconds` is closed. A connection that breaks during a write is
closed, and the write goes on over a new one. The library sets no time limit on writes, so Beryllium does: an operation
with no answer within `OperationTimeoutSeconds` closes its connection and goes on over a new one, as for a broken one.
The library waits for an answer on the calling thread before it hands back control, so each operation runs on its own
thread pool thread, which the timeout or a service stop can give up on at once; the operation also carries that time
limit to the library, which releases the thread then, and the connection is closed without waiting for it.
The library limits only the TCP connect, so Beryllium limits the TLS handshake and the bind of every connection (the
event stream's and the pool's) to `ConnectTimeoutSeconds` each, and the Monitor Events request and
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

Beryllium writes its log, including every reported change, to rolling text files, not the Windows Event Log (only a start that fails before the log file is open goes there, see *When the service does not start*). Settings are in `FileLogging`:

| Setting | Default | Meaning |
|---|---|---|
| `Directory` | `logs` | Log folder. The shipped `appsettings.json` sets the absolute path `C:\Services\Beryllium\logs`, the install folder below; change it if you install elsewhere. A relative path is taken from the folder of `Beryllium.exe`. Environment variables are expanded, e.g. `%ProgramData%\Beryllium\logs`. In JSON, double each backslash. Created if missing. |
| `MinimumLevel` | `Information` | `Verbose`, `Debug`, `Information`, `Warning`, `Error` or `Fatal`. Framework messages (.NET hosting) are kept at `Warning` and above, except start and stop messages. `Debug` logs every raw event (its type, entry, attribute and perpetrator, without its value; events the decoder does not understand log their type and length, and their raw bytes only for data that holds no values). |
| `RollingInterval` | `Day` | When to start a new file: `Year`, `Month`, `Day`, `Hour` or `Minute`. `Infinite` keeps one file, `beryllium.log`, split only by the size limit. |
| `RetainedFileCount` | `31` | Number of files kept; older ones are deleted. |
| `FileSizeLimitMB` | `50` | A new file is started early when the current one reaches this size. |

Files are named `beryllium-20261209.log` (with `_001`, `_002`, … when the size limit splits a day). Each line is `yyyy-MM-dd HH:mm:ss.fff zzz [LVL] message`.

**Driver trace files.** A driver can also have a file of its own: `"TraceFile": "users-.log"` in its entry in `Drivers`. It gets a copy of every line about that driver: each change before the handler gets it, the handler's own log lines while it handles a change, retries, dropped events, write-back results, and the driver's worker messages (of all its workers, including those still running at shutdown). Lines are matched to the driver by its `Name`, so a name may not begin or end with spaces (the service refuses it). The main log keeps all of them too. A relative path is taken from `FileLogging:Directory` (`"traces\\users-.log"` puts it in a subfolder, created if missing); environment variables are expanded. The file uses the main log's `MinimumLevel`, `RollingInterval`, `RetainedFileCount` and `FileSizeLimitMB`, and the date goes before the extension (`users-20261209.log`). Leave `TraceFile` out, or empty, for no trace file. The service doesn't start if a trace file is not a file name (a folder, a path ending in `\`, characters Windows doesn't allow in names, such as `?`, `:` or `*`), if its folder can't be written, if two drivers name the same file, or if a driver names the main log file; the error names the driver. A trace file holds DNs and attribute values like the main log, so keep its folder just as closed.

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
| `beryllium.delivery.queue.depth` | up-down counter | `filter` | events waiting in memory for delivery, also while the stream reconnects |
| `beryllium.spool.pending` | up-down counter | `filter` | events in `pending.db` (as `--pending` shows; read at most every 5 s) |
| `beryllium.spool.poison` | up-down counter | `filter` | events in the `poison_events` table |
| `beryllium.handlers.paused` | gauge | | 1 while the handlers are paused (`--pause`) and changes are only queued, else 0 |
| `beryllium.handler.duration` | histogram (s) | `filter`, `outcome` | one handler call; outcome `success`, `retry` (`TransientHandlerException`) or `failed` (any other exception) |
| `beryllium.handler.retries` | counter | `filter` | calls made again after a transient failure (counted when the wait ends) |
| `beryllium.handler.dropped` | counter | `filter` | events dropped because the handler threw |
| `beryllium.delivery.lag` | histogram (s) | `filter` | from reading an event to delivering it, including time pending across restarts |
| `beryllium.ldap.pool.connections` | up-down counter | `account`, `state` | open write-back connections, `busy` or `idle` |
| `beryllium.ldap.pool.reconnects` | counter | `account`, `reason` | pooled connections found broken (`connection-error`) or dead after idling (`stale`) and replaced |
| `beryllium.writeback.records` | counter | `filter`, `change_type`, `outcome` | Records from handlers: `applied` or `failed` |
| `beryllium.writeback.refused` | counter | `filter`, `reason` | responses none of whose records were applied: `no-password` |

With `PersistPendingEvents` on (the default), every driver configured gets a `spool.pending` and `spool.poison` value,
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

Alerts worth setting: `stream.connected` = 0 for more than a few minutes; `handlers.paused` = 1 for longer than an update takes (a forgotten `--resume`); `stream.idle` above what is normal for the
directory; `spool.pending` growing for a driver (its handler or the system it talks to is down or slow); `spool.poison`, `handler.dropped`, `writeback.refused` or `writeback.records` with outcome `failed` above 0;
the `delivery.lag` 95th percentile above what the handlers' systems expect.

## Install as a Windows service (elevated PowerShell)

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o C:\Services\Beryllium
New-Service -Name Beryllium -BinaryPathName "C:\Services\Beryllium\Beryllium.exe" `
  -DisplayName "eDirectory Change Monitor" -StartupType Automatic
```

Don't start it yet: it refuses to start without the settings and handlers below.

Publish each handler assembly into its own folder, for example under `C:\Services\Beryllium\Handlers`:
`dotnet publish -c Release -o C:\Services\Beryllium\Handlers\Acme.Handlers` in the handler's project. The drivers give
the full path of the `.dll` there (see *Handler assemblies*). A new
release of Beryllium leaves that folder alone, since `dotnet publish` only adds and replaces files.

Create the server settings file `C:\Services\config\appsettings.json` with this server's values. A new file starts with a placeholder host and can be read only by administrators, SYSTEM and the service. A file that is there already (another service may use it) keeps its contents and permissions; the service is only given read access to it:

```powershell
New-Item -ItemType Directory -Force C:\Services\config
$settings = "C:\Services\config\appsettings.json"
if (Test-Path $settings) {
    icacls.exe $settings /grant "NT SERVICE\Beryllium:R"
} else {
    '{ "Beryllium": { "Host": "ldap.example.com" } }' | Set-Content $settings -Encoding utf8
    icacls.exe $settings /inheritance:r /grant "Administrators:F" "SYSTEM:F" "NT SERVICE\Beryllium:R"
}
```

Then edit the file: in a new one, replace `ldap.example.com` with the eDirectory server; in one that was there already, add a `Beryllium` section with `Host`, which is required and empty in the shipped settings. Add the other settings the server needs too (see *Configure*). If an existing file is readable by more accounts than the services that use it, narrow its permissions yourself, keeping every one of those services.

Run it under a dedicated service account. It needs write access to the log folder (`C:\Services\Beryllium\logs`) and creates `%ProgramData%\Beryllium\PendingEvents` (see *Pending events*). Grant the log folder, for example:

```powershell
New-Item -ItemType Directory -Force C:\Services\Beryllium\logs, C:\ProgramData\Beryllium\PendingEvents
icacls.exe C:\Services\Beryllium\logs /grant "NT SERVICE\Beryllium:(OI)(CI)M"
icacls.exe C:\ProgramData\Beryllium\PendingEvents /grant "NT SERVICE\Beryllium:(OI)(CI)M"
```

Restrict `PendingEvents` to SYSTEM, Administrators and the service account (it holds attribute values), e.g. `icacls.exe C:\ProgramData\Beryllium\PendingEvents /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "NT SERVICE\Beryllium:(OI)(CI)M"`. A folder left by a console run under your own account is fixed the same way.

Register the service's event log source once, so that a start that fails before there is a log file can say why in the Application event log (the service account may not create it itself):

```powershell
if (-not [System.Diagnostics.EventLog]::SourceExists("Beryllium")) {
    [System.Diagnostics.EventLog]::CreateEventSource("Beryllium", "Application")
}
```

With the settings, handlers and permissions in place, start the service:

```powershell
Start-Service Beryllium
```

### When the service does not start

Invalid settings, or a file they name that cannot be used, stop the start; the service never runs with settings it has
not checked. It then reports itself **stopped with an error** to Windows, not crashed: it exits without an unhandled
exception, so Windows Error Reporting collects nothing, and the service's recovery actions (*Restart the service* on the
Recovery tab, `sc.exe failure`) do not start it again, which would only fail the same way in a loop. Recovery actions
do run for such a stop if "Enable actions for stops with errors" is set (`sc.exe failureflag Beryllium 1`); leave it off.

- `Start-Service` fails, and the System event log has event 7024 from the Service Control Manager with the service's
  error code: **1610** ("The configuration data for this product is corrupt") when the settings are invalid or the log
  cannot be started, **1064** ("An exception occurred in the service when handling the control request") for any other
  error at startup, such as a pending events database another Beryllium process holds.
- The log file names what to fix: every invalid setting, as a list, or the error. The settings are checked before the
  service reports that it is running, so an invalid one never shows the service as started.
- Without a log file (invalid `FileLogging` settings, a log folder the service cannot write), the message is in the
  Application event log, from source `Beryllium` (registered above), and in a console run on the console.
- `Beryllium.exe` run from a console exits with the same code (`$LASTEXITCODE`) after writing the message.
