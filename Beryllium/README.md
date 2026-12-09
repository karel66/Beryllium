# Beryllium

A .NET 10 Windows service that watches NetIQ/OpenText eDirectory and reports object and attribute changes. It implements event capture option **EC-1** from the PROVEN functional specification (section 4.1).

## How it works

- **eDirectory LDAP Event Services**: the service sends the Monitor Events extended operation (`2.16.840.1.113719.1.27.100.79`). eDirectory then streams every create, delete, rename, move, add-value, delete-value, remove-attribute and password-change event as intermediate responses (`…100.81`).
- **LDAP library**: all LDAP traffic uses the managed `Novell.Directory.Ldap.NETStandard` library. `System.DirectoryServices.Protocols` (wldap32) is not used, because it cannot receive the stream of intermediate responses that Monitor Events produces. Connections, TLS, certificate checks and binding are in `Ldap/LdapConnectionFactory.cs`; the event stream is in `Ldap/EdirEventStream.cs` and its notification decoder in `Ldap/EdirEvents.cs`. This departs from assumption A-06 in the PROVEN spec, which names `System.DirectoryServices.Protocols`.
- **Scoping**: events are server-wide. Each entry in `EDirectory:Filters` keeps only events for entries under its `BaseDn` (per `Scope`; for a rename or move, the old or the new DN), on the attributes in `Attributes`, of the types in `ChangeTypes`. The LDAP `Filter` is checked per event with a base search on the entry that returns no attributes, limited to `ConnectTimeoutSeconds` (at least 10 s). For a filter that matches everything (`(objectClass=*)` or empty), only value events are checked, to see whether the entry still exists. Deletes, and entries that cannot be read (no rights, referral), are reported on scope alone. When the entry is already gone (deleted, renamed or moved since the event), `Add`, `ModDn` and `PasswordChange` are still reported, but value events are skipped: a delete sends `DeleteEntry` followed by a `DeleteValue` for every value, and those are not reported as separate `Modify` changes. The same applies to value events on the old DN of an entry that has been renamed or moved since.
- **One change per event**: every eDirectory event is reported as it arrives, as one `DirectoryChangeEvent`. Nothing is grouped or held back; the only state kept is the queue of events not handled yet (see *Pending events*).
  - `ChangeType`: `CreateEntry` → `Add`, `DeleteEntry` → `Delete`, `RenameEntry` and `MoveSourceEntry` → `ModDn` (with `PreviousDn`), `AddValue`/`DeleteValue`/`DeleteAttribute` → `Modify`, `ChangePassword` → `PasswordChange`, any other configured type → `Other`. `MoveDestEntry` is skipped, because the `MoveSourceEntry` that follows names both DNs.
  - `AttributeChanges` holds at most one entry: the attribute and the single value the event carries (`Added` or `Removed`; `Removed` with no value means the whole attribute was removed). There are no old values: one LDAP operation produces several changes, for example a replace gives `Removed` per old value, `Removed` for the attribute and `Added` per new value.
  - The change also carries `EventType`, `EventId` (DS timestamp `seconds.replica.event`), `EventTime`, `Perpetrator`, `ObjectClass`, `Syntax` and `Replayed`. `DetectedAt` is when the service received the event, not when the handler runs.
- **Password changes**: reported from the `ChangePassword` event as `PasswordChange`, without values. Value events on `PasswordAttributes` are never reported. The defaults include `privateKey` and `publicKey`, because that is where an LDAP password change shows up on eDirectory.
- **Pending events**: with `PersistPendingEvents` (on by default), every event a filter takes is written to disk, and flushed, before it is queued, and deleted once the handler has returned (or the filter check skipped it). Events still queued when the service stops, crashes or reconnects, or when a worker is cancelled, are therefore handled by the filter's next worker, before any new event, with `Replayed = true`. Delivery is **at least once**: if the service stops while a handler is running, that event is handled again, so handlers should cope with repeats (`EventId` identifies an event). A handler that throws does not get the event again. An event whose filter check fails (ending the session) is retried in the next session and dropped, with an error, after 3 failures; connection errors and timeouts don't count, since they say nothing about the event. The filter check for a replayed event runs against the directory as it is at that moment. The files are in `PendingEventsDirectory` (default `%ProgramData%\Beryllium\PendingEvents`), one subfolder per filter and one JSON file per event. They hold DNs and attribute values (never password attributes), so when the service creates the folder, only SYSTEM, Administrators and the account that created it can open it. An existing folder keeps its permissions: if it was created by a console run under another account, the service can't write it and refuses to start, naming the folder and the `icacls` command to fix it (see the install steps). Each filter's folder is locked while in use, so a second Beryllium process (a console run next to the service) refuses to start instead of replaying or deleting the service's events; give it its own `PendingEventsDirectory`. Filter names must not contain characters a file name can't hold, since they name these folders. A file that cannot be parsed is renamed to `.bad` and logged; one that is locked (antivirus, backup) is skipped for that session and tried again; events in the folder of a filter that is no longer configured are logged and not handled. If the disk cannot be written, events are kept in memory only and an error is logged until writing works again.
- **Gaps**: eDirectory cannot replay events, so changes made while no stream is open (service stopped, connection lost, reconnect back-off) are **not reported**. After a reconnect the service logs a warning with the period that was missed. There is no baseline or resync.
- **One worker thread and one handler class per filter**: the event reader maps each event once and posts it to the worker of every filter whose base DN, scope, attributes and change types match. Each worker is a dedicated thread (named `Filter <name>`) with its own queue and its own LDAP connection for the filter check, so filters run in parallel and a slow handler only delays its own filter. Within a filter, changes are handled one at a time in event order; across filters there is no ordering. When a worker's LDAP connection has dropped (idle timeout, firewall), it opens a new one and tries again; if that fails too, the worker ends the session, which reconnects. When a session ends, workers finish what is queued. A worker still busy after 30 seconds is cancelled and its LDAP connection dropped (its queued events stay on disk for the next worker); if its handler ignores the cancellation, the next session waits for it to return (logging a warning once a minute), so a handler is never called by two threads at once.
- **Loopback prevention**: a filter can have its own service account, `ServiceAccountDn` with `ServiceAccountPassword`, which its handler uses to write to eDirectory. Changes whose perpetrator is that DN are not reported to that filter (compared case-insensitively, ignoring spaces around `,` and `=`), so a handler never reacts to its own writes. They are dropped on the reader side, before they are queued or saved, and logged at `Debug`. Other filters still see them. A handler gets the account by taking `MonitoredSearch` in its constructor, and connects with `LdapConnectionFactory.CreateServiceAccountConnectionAsync(filter, ct)`. Give every filter that writes its own account: a write made with the monitor's `BindDn`, or another filter's account, is reported as usual. The service refuses to start if a filter has a DN without a password, a password without a DN, or a DN that is not an LDAP DN. Verified live by the loopback integration test, which uses the service accounts of the first two configured filters that have one (a1 and a2): two filters watch a temporary container, each account changes an entry there, and each change reaches only the other account's filter. The test gives both accounts write rights inside that container only (its ACL). It reads their passwords from `EDirectory:Filters:<index>:ServiceAccountPassword` in user secrets or the environment.
- **Handlers**: each filter's changes go to the class named after it: the filter name in PascalCase plus `Handler` (`users` → `UsersHandler`, `groups` → `GroupsHandler`, `hr-users` → `HrUsersHandler`). The class must implement `IDirectoryChangeHandler`, live in this project, and can take any registered service in its constructor. One instance per filter lives as long as the service. The service refuses to start if a filter has no handler class, more than one, or a name that does not start with a letter; the error names the class. `UsersHandler` and `GroupsHandler` derive from `LoggingFilterHandler`, which writes each change to the log file (and to the console in a console run); override `HandleAsync` to do more. Exceptions thrown by a handler, including its own timeouts (`TaskCanceledException`), are logged and the worker carries on.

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
- **End to end**: setting and clearing `telephoneNumber` on a user under `ou=users,o=xiam` is reported live as `AddValue`, then `DeleteValue` and `DeleteAttribute` changes, each with its value and perpetrator.

- **Rename** (verified by the rename/move integration test): `DeleteValue` of the old RDN value, `AddValue` of the new one, then `RenameEntry` with `entry` = old DN and `newDN` = the full new DN. Reported as `ModDn` from `RenameEntry`, plus the two `Modify` changes on the RDN attribute.
- **Move** (verified): `MoveDestEntry` comes **first**, with `entry` = new DN and no `newDN`, followed by value events re-adding the entry's values at the new DN. `MoveSourceEntry` comes last, with `entry` = old DN and `newDN` = full new DN. Reported as one `ModDn` from `MoveSourceEntry`; the re-added values are reported as `Modify` changes on the new DN.
- **Create**: `CreateEntry` then `AddValue` for every value, including operational ones such as `GUID` and `creatorsName`. **Delete**: `DeleteEntry` then `DeleteValue` for every value. Internal `Obituary` values also appear during rename, move and delete.
- **Password change** (verified by the password integration test): an LDAP `userPassword` replace produces a `ChangePassword` event plus `DeleteValue`/`AddValue` on `privateKey` and `publicKey`, with no event on `userPassword`. `ChangePassword` uses the general event format, not the entry format: `[1]` time, `[2]` milliseconds, `[3]` verb, `[4]` process, `[5]` perpetrator, `[7]` values (container DN, entry DN, an integer and 6 bytes). Its timestamp has no replica or event counter (`seconds.0.0`). Events the decoder does not understand are logged with their raw bytes at `Debug`.

The rename/move, password and loopback tests create objects (the password test a throwaway user), so they need `IntegrationTest:CreateObjects=true` in addition to `IntegrationTest:Enabled`. They work only inside a temporary `ou=beryllium-test-<id>` container under `IntegrationTest:TempParentDn` (default `o=Xiam`) and delete it afterwards. After a move, eDirectory answers deletes with `Busy` (51) until it has finished the move in the background, so the tests retry. If a test crashes and leaves a container behind, run the tests with `IntegrationTest:CleanupLeftovers=true`: that deletes every `ou=beryllium-test-*` container directly under `TempParentDn`, and nothing else.

## Configure

Edit `appsettings.json` → `EDirectory`. `EventTypes` takes the names in `Ldap/EdirEvents.cs` or raw eDirectory event numbers. Don't store the password in the file. Set it as an environment variable on the service instead:

```powershell
[Environment]::SetEnvironmentVariable("EDirectory__BindPassword", "<secret>", "Machine")
```

A filter's service account password goes the same way, by the filter's position in `Filters` (0 = first):

```powershell
[Environment]::SetEnvironmentVariable("EDirectory__Filters__0__ServiceAccountPassword", "<secret>", "Machine")
```

### Logging

Beryllium writes its log, including every reported change, to rolling text files, not the Windows Event Log. Settings are in `FileLogging`:

| Setting | Default | Meaning |
|---|---|---|
| `Directory` | `logs` | Log folder. The shipped `appsettings.json` sets the absolute path `C:\Services\Beryllium\logs`, the install folder below; change it if you install elsewhere. A relative path is taken from the folder of `Beryllium.exe`. Environment variables are expanded, e.g. `%ProgramData%\Beryllium\logs`. In JSON, double each backslash. Created if missing. |
| `MinimumLevel` | `Information` | `Verbose`, `Debug`, `Information`, `Warning`, `Error` or `Fatal`. Framework messages (.NET hosting) are kept at `Warning` and above, except start and stop messages. `Debug` logs every raw event, with its value. |
| `RollingInterval` | `Day` | When to start a new file: `Year`, `Month`, `Day`, `Hour` or `Minute`. `Infinite` keeps one file, `beryllium.log`, split only by the size limit. |
| `RetainedFileCount` | `31` | Number of files kept; older ones are deleted. |
| `FileSizeLimitMB` | `50` | A new file is started early when the current one reaches this size. |

Files are named `beryllium-20261209.log` (with `_001`, `_002`, … when the size limit splits a day). Each line is `yyyy-MM-dd HH:mm:ss.fff zzz [LVL] message`.

The log holds DNs and attribute values, so keep the folder readable only by administrators and the service account. When run in a console (not as a service), lines also go to the console. If the `FileLogging` settings are invalid or the folder can't be written, the service doesn't start; that error happens before there is a log file, so it shows only on the console or in the Service Control Manager's error. Configuration errors found later (in `EDirectory`) are written to the log file.

## Install as a Windows service (elevated PowerShell)

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o C:\Services\Beryllium
New-Service -Name Beryllium -BinaryPathName "C:\Services\Beryllium\Beryllium.exe" `
  -DisplayName "eDirectory Change Monitor" -StartupType Automatic
Start-Service Beryllium
```

Run it under a dedicated service account. It needs write access to the log folder (`C:\Services\Beryllium\logs`) and creates `%ProgramData%\Beryllium\PendingEvents` (see *Pending events*). Grant the log folder, for example:

```powershell
New-Item -ItemType Directory -Force C:\Services\Beryllium\logs, C:\ProgramData\Beryllium\PendingEvents
icacls.exe C:\Services\Beryllium\logs /grant "NT SERVICE\Beryllium:(OI)(CI)M"
icacls.exe C:\ProgramData\Beryllium\PendingEvents /grant "NT SERVICE\Beryllium:(OI)(CI)M"
```

Restrict `PendingEvents` to SYSTEM, Administrators and the service account (it holds attribute values), e.g. `icacls.exe C:\ProgramData\Beryllium\PendingEvents /inheritance:r /grant:r "SYSTEM:(OI)(CI)F" "Administrators:(OI)(CI)F" "NT SERVICE\Beryllium:(OI)(CI)M"`. A folder left by a console run under your own account is fixed the same way.
