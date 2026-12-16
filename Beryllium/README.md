# Beryllium

A .NET 10 Windows service that watches NetIQ/OpenText eDirectory and reports object and attribute changes. It implements event capture option **EC-1** from the PROVEN functional specification (section 4.1).

## How it works

- **eDirectory LDAP Event Services**: the service sends the Monitor Events extended operation (`2.16.840.1.113719.1.27.100.79`). eDirectory then streams every create, delete, rename, move, add-value, delete-value, remove-attribute and password-change event as intermediate responses (`…100.81`).
- **LDAP library**: all LDAP traffic uses the managed `Novell.Directory.Ldap.NETStandard` library. `System.DirectoryServices.Protocols` (wldap32) is not used, because it cannot receive the stream of intermediate responses that Monitor Events produces. Connections, TLS, certificate checks and binding are in `Ldap/LdapConnectionFactory.cs`; the event stream is in `Ldap/EdirEventStream.cs` and its notification decoder in `Ldap/EdirEvents.cs`. This departs from assumption A-06 in the PROVEN spec, which names `System.DirectoryServices.Protocols`.
- **Scoping**: events are server-wide. Each entry in `Beryllium:Filters` keeps only events for entries under its `BaseDn` (per `Scope`; for a rename or move, the old or the new DN), on the attributes in `Attributes`, of the types in `ChangeTypes`. The LDAP `Filter` is checked per event, as the event arrives (see *Filter checks*), with a base search on the entry that returns no attributes, limited to `ConnectTimeoutSeconds` (at least 10 s). For a filter that matches everything (`(objectClass=*)` or empty), only value events are checked, to see whether the entry still exists. Deletes, and entries that cannot be read (no rights, referral), are reported on scope alone. When the entry is already gone (deleted, renamed or moved in the moments since the event), `Add`, `ModDn` and `PasswordChange` are still reported, but value events are skipped: a delete sends `DeleteEntry` followed by a `DeleteValue` for every value, and those are not reported as separate `Modify` changes. The same applies to value events on the old DN of an entry that has been renamed or moved since.
- **One change per event**: every eDirectory event is reported as it arrives, as one `DirectoryChangeEvent`. Nothing is grouped or held back; the only state kept is the queue of events not handled yet (see *Pending events*).
  - `ChangeType`: `CreateEntry` → `Add`, `DeleteEntry` → `Delete`, `RenameEntry` and `MoveSourceEntry` → `ModDn` (with `PreviousDn`), `AddValue`/`DeleteValue`/`DeleteAttribute` → `Modify`, `ChangePassword` → `PasswordChange`, any other configured type → `Other`. `MoveDestEntry` is skipped, because the `MoveSourceEntry` that follows names both DNs.
  - `AttributeChanges` holds at most one entry: the attribute and the single value the event carries (`Added` or `Removed`; `Removed` with no value means the whole attribute was removed). There are no old values: one LDAP operation produces several changes, for example a replace gives `Removed` per old value, `Removed` for the attribute and `Added` per new value.
  - The change also carries `DeliveryId` (unique per filter, kept across replays), `EventType`, `EventId` (DS timestamp `seconds.replica.event`, not unique), `EventTime`, `Perpetrator`, `ObjectClass`, `Syntax` and `Replayed`. `DetectedAt` is when the service received the event, not when the handler runs.
- **Password changes**: reported from the `ChangePassword` event as `PasswordChange`, without values. Value events on `PasswordAttributes` are never reported. The defaults include `privateKey` and `publicKey`, because that is where an LDAP password change shows up on eDirectory.
- **Pending events**: with `PersistPendingEvents` (on by default), every event that passes a filter's check is committed to disk before it is queued for delivery, and deleted once the handler has returned; events the filter rejects are never written. Events still waiting for their check when a session ends or the service stops are written too, marked unchecked, and checked when read back; a crash loses those, since they were only in memory. Events still queued when the service stops, crashes or reconnects, or when a worker is cancelled, are therefore handled by the filter's next session, before any new event, with `Replayed = true`. Delivery is **at least once**: if the service stops while a handler is running, that event is handled again, so handlers should cope with repeats (`DeliveryId` identifies an event; `EventId` is not unique). A handler that throws does not get the event again. An event whose filter check fails (ending the session) is retried in the next session and dropped, with an error, after 3 failures; server-wide errors (connection lost, timeouts, server busy or unavailable, a failed reconnect or bind) don't count, since they say nothing about the event. Only events saved to disk are counted (a failing event is saved for this). A dropped event is moved to the `poison_events` table with the last error. An event saved after passing its check is not checked again when replayed, so a receiver that was down for hours still gets changes to entries deleted or renamed since; one saved unchecked is checked against the directory as it is when read back. Events are kept in one SQLite database, `pending.db` in `PendingEventsDirectory` (default `%ProgramData%\Beryllium\PendingEvents`), in WAL mode with full sync: table `events` holds each filter's queued events in order, `poison_events` the ones set aside. One writer thread commits whatever is queued in one transaction, so a burst costs one flush rather than one per event; an event is queued for delivery only once its batch is committed (the filter checks go on meanwhile), while deleting a handled event is not waited for (if the deletion is lost in a crash, the event is handled again). The database holds DNs and attribute values (never password attributes), so when the service creates the folder, only SYSTEM, Administrators and the account that created it can open it. An existing folder keeps its permissions: if it was created by a console run under another account, the service can't write it and refuses to start, naming the folder and the `icacls` command to fix it (see the install steps). The folder is locked while in use, so a second Beryllium process (a console run next to the service) refuses to start instead of replaying or deleting the service's events; give it its own `PendingEventsDirectory`. Filter names must be unique, since events are stored under them. An event that cannot be read back is moved to `poison_events` and logged; events of a filter that is no longer configured stay in the database, are logged at startup and are not handled. A database that cannot be opened (damaged) stops the service with a message; move it aside to start with an empty one. Event files from earlier versions (one folder per filter, one JSON file per event) are not imported: the service logs how many each folder holds. `Beryllium.exe --pending` lists the pending and set-aside events per filter, also while the service runs. If the disk cannot be written, events are kept in memory only and an error is logged until writing works again.
- **Gaps**: eDirectory cannot replay events, so changes made while no stream is open (service stopped, connection lost, reconnect back-off) are **not reported**. After a reconnect the service logs a warning with the period that was missed. There is no baseline or resync.
- **Filter checks**: the event reader maps each event once and, for every filter whose base DN, scope, attributes and change types match, queues it for the filter check. `FilterCheckWorkers` threads (default 2, 1 to 32; named `Filter check #1`, ...), shared by all filters, each with one LDAP connection, check events as they arrive, so a change is judged against the entry as it is moments after the change, however slow the receiver. An entry's events always go to the same thread, so they are checked in order. Each thread queues up to 10,000 events; when one is full the event reader waits for it (eDirectory's events then wait in the stream). When a check thread's LDAP connection has dropped (idle timeout, firewall), it opens a new one and tries again; if that fails too, it ends the session, which reconnects. The service refuses to start if `FilterCheckWorkers` is outside 1 to 32.
- **Worker threads and one handler per filter**: events that pass the check go to the filter's delivery worker. Each filter has one worker by default; a worker is a dedicated thread (named `Filter <name>`) with its own queue and no LDAP connection, so filters run in parallel and a slow handler only delays its own filter. With one worker, a filter's changes are handled one at a time in event order; across filters there is no ordering.
- **More workers per filter**: set a filter's `"Workers": 4` (1 to 32) to handle different entries in parallel. Each event goes to a worker (`Filter <name> #2`, ...) chosen by its entry's DN, so changes to one entry are still handled one at a time and in event order; changes to different entries are not ordered against each other. A rename or move goes to the worker of the new DN, where the entry's later changes go too; changes still queued under the old DN may be sent alongside it. Events replayed after a restart go to the same worker as before. The filter's handler is shared, so with `Workers` above 1 the receiver gets up to that many requests at once (never two for the same entry). When the receiver is down or busy, the workers of a filter wait together: after a failure none of them sends until the wait is over, then one sends a probe, and the others go on once it gets through (see **REST**). The service refuses to start if `Workers` is outside 1 to 32. When a session ends on its own, the check threads finish what is queued and then the workers do, within 30 seconds in all; a thread still busy then is cancelled (a check thread's LDAP connection is dropped; queued events stay on disk for the next session). Stopping the service, also during that wait, cancels check threads and workers at once, without waiting on retries, and leaves in-flight and queued events on disk (with `PersistPendingEvents` off they are dropped, with a warning naming how many); if a handler ignores cancellation, shutdown waits up to 10 seconds (the host allows 25 seconds in all) and the next session waits for it to return (logging a warning once a minute), so an entry's changes are never handled by two threads at once.
- **Loopback prevention**: a filter can name an `Account` (`"Account": { "User": "<dn>" }`), the account that acts on its changes (for example the one its receiver's LDIF answers are written back with, see *Write-back*). Changes whose perpetrator is that DN are not reported to that filter (compared case-insensitively, ignoring spaces around `,` and `=`), so whatever handles the filter never reacts to its own writes. They are dropped on the reader side, before they are queued or saved, and logged at `Debug`. Other filters still see them. Beryllium binds as that account only to write back, and only when the `Account` has a `Password`; for loopback prevention alone it needs none. The service refuses to start if an `Account` user is not an LDAP DN, or if `Account` is still a plain DN string (the form before write-back). Verified live by the loopback integration test: two filters watch a temporary container, one with the monitor's own account (`Beryllium:Credentials:User`) as its `Account` and one with the first configured filter account (a1); the monitor account changes an entry there, and the change reaches only the other filter.
- **Handlers**: every filter sends its changes to its `Url` (see *REST*); the service refuses to start if a filter has none. One handler per filter lives as long as the monitoring session. Exceptions thrown by a handler are logged and the worker carries on.
- **REST**: `RestHandler` writes each change to the log file (and to the console in a console run) and sends it to the filter's `"Url": "https://…"` with an HTTP `POST` as JSON (camelCase, enums as strings, times ISO 8601): `filter` (its name), `account` (its `Account`, or `null`), `deliveryId`, then the change: `changeType`, `eventType`, `dn`, `previousDn`, `attributeChanges` (`attribute`, `kind`, `addedValues`, `removedValues`), `perpetrator`, `objectClass`, `changeTime`, `replayed`. The change's `EventId`, `EventTime`, `Syntax` and `DetectedAt` are not sent (they are in the log); `changeTime` is the time of the change where eDirectory gives it, otherwise when the service received the event. The header `X-Beryllium-Delivery-Id` carries `deliveryId`: a GUID made when the event is queued for the filter and saved with it, so it is the same on every attempt and after a restart, and never shared by two changes. A 2xx answer means delivered; its body may carry LDIF records for Beryllium to apply (see *Write-back*). No answer within `Beryllium:Rest:TimeoutSeconds` (30), 408, 429 or 5xx is tried again after 1 s, doubling up to `Rest:MaxRetryDelaySeconds` (300), each wait randomized by ±25 % so services and filters sharing a receiver do not retry in step, or after the server's `Retry-After` (plus up to 25 %, never earlier), until it succeeds. The wait is per filter, not per worker: while it runs none of the filter's workers sends, so a receiver that is coming back is not hit by every worker at once, and an event that arrives meanwhile waits instead of running into its own timeout. When the wait is over, one worker sends its event as a probe: another transient failure starts a wait twice as long, while any other answer (2xx, or a refusal such as 400) lets all workers go on and resets the wait to 1 s; the filter's later events wait (with more than one worker, only those on the same worker), keeping the order, and stay in the pending-events folder. Any other answer (400, 401, 404, ...) is logged as an error with the start of the answer and the event is dropped. Since delivery is at least once (a stop or reconnect during a retry sends the event again later), the receiver should ignore a `deliveryId` it has seen. The URL is required and must be `https`, or `http` to localhost; the service refuses to start otherwise. The shipped `appsettings.json` has placeholder `http://127.0.0.1:5080/...` URLs; set the real ones in the server settings file. Every request is signed (see *Request signing*).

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
- **Password change** (verified by the password integration test): an LDAP `userPassword` replace produces a `ChangePassword` event plus `DeleteValue`/`AddValue` on `privateKey` and `publicKey`, with no event on `userPassword`. `ChangePassword` uses the general event format, not the entry format: `[1]` time, `[2]` milliseconds, `[3]` verb, `[4]` process, `[5]` perpetrator, `[7]` values (container DN, entry DN, an integer and 6 bytes). Its timestamp has no replica or event counter (`seconds.0.0`). Events the decoder does not understand are logged with their raw bytes at `Debug`.
- **Write-back** (verified by the write-back integration test, 2026-12-15): add, modify (replace and multi-valued add), modrdn with `deleteoldrdn: 1` (the old RDN value is gone afterwards), base64 UTF-8 values and delete, all over one pooled connection. A modify of a missing entry answers 32 with `NDS error: no such entry (-601)`, and the records after it are still applied. eDirectory keeps telephone numbers as given, so the LDIF fold matters: a continuation drops exactly one leading space.
- **groupMembership** (verified by the group-membership integration test, 2026-12-15): writing a user's `groupMembership` over LDAP does not change the group's `member`; each added value arrives as its own `AddValue` event, and a removed one as `DeleteValue` with the group's DN. Adding `member` back from a write-back works as a separate account (a1) with no "value exists" conflict.

The `IntegrationTest` switches are in `appsettings.Development.json` (copied next to the test exe and read by the integration tests only; the service ignores the section, and outside Development does not load the file). Environment variables such as `IntegrationTest__Enabled=false` override them.

The rename/move, password, loopback, write-back and group-membership tests create objects (the password test a throwaway user), so they need `IntegrationTest:CreateObjects=true` in addition to `IntegrationTest:Enabled`. They work only inside a temporary `ou=beryllium-test-<id>` container under `IntegrationTest:TempParentDn` (default `o=org`) and delete it afterwards. After a move, eDirectory answers deletes with `Busy` (51) until it has finished the move in the background, so the tests retry. If a test crashes and leaves a container behind, run the tests with `IntegrationTest:CleanupLeftovers=true`: that deletes every `ou=beryllium-test-*` container directly under `TempParentDn`, and nothing else.

## Configure

Settings are read from two files, in this order:

1. `appsettings.json` next to `Beryllium.exe`: the shipped defaults, replaced by each new release.
2. `..\config\appsettings.json`, the **server settings file**: one folder up from `Beryllium.exe`, then `config`. With the install folder below that is `C:\Services\config\appsettings.json`. It is not part of the published package, so a new release never overwrites it. Put each server's own values here (`Host`, `Credentials`, `Rest:Seed`, certificate settings, filters' `Account` and `Url`, ...). It is optional; the log says at startup whether it was found.

A setting in the server file overrides the same setting in `appsettings.json`; settings it leaves out keep their shipped value. User secrets (in Development), environment variables (`Beryllium__Host`) and command-line arguments (`--Beryllium:Host=...`) override both. Changes take effect when the service is restarted. The repository has a template in `config\appsettings.json`, which `dotnet run` also picks up during development.

Lists such as `Filters` merge by position, not by name: the first filter in the server file overrides the first one in `appsettings.json` setting by setting (as the password environment variables below do). So either keep `Filters` in one file, or override single values by index.

If another service installed in `C:\Services` (Rubidium, for example) also reads `C:\Services\config\appsettings.json`, both read the same file; their sections don't overlap, but each service account can read the other's settings.

`Beryllium` settings: `EventTypes` takes the names in `Ldap/EdirEvents.cs` or raw eDirectory event numbers.

### Credentials

The account the monitor binds with (it needs administrative rights to monitor events) is `Beryllium:Credentials`. A filter's `Account` has the same form. Its `Password` is optional: without one the account only serves loopback prevention; with one, Beryllium writes back as it (see *Write-back*):

```json
"Beryllium": {
  "Credentials": { "User": "cn=admin,ou=users,ou=administration,o=sys", "Password": "<output of Beryllium.exe --protect>" },
  "Filters": [
    { "Name": "users", ..., "Account": { "User": "cn=a1,ou=accounts,ou=administration,o=sys", "Password": "<output of Beryllium.exe --protect>" },
      "Url": "https://idm.example/beryllium/users", "Workers": 1 }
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

The values can also be set as environment variables, e.g. `Beryllium__Credentials__Password` or `Beryllium__Filters__0__Account__Password`, and a filter's settings by its position in `Filters` (0 = first), e.g. `Beryllium__Filters__0__Url`. Without `Beryllium:Credentials` the monitor binds anonymously, which eDirectory refuses for event monitoring.

For development, `appsettings.Development.json` holds the lab host, credentials, sample signing seed and a certificate thumbprint in `CurrentUser\My` (no elevation needed to make one: use `-CertStoreLocation Cert:\CurrentUser\My` and skip the icacls step), and `--protect` reads it when `DOTNET_ENVIRONMENT=Development`. Those encrypted credentials decrypt only on the computer that has that certificate.

### Request signing

Every POST carries two headers that let the receiver check who sent it, that the body is unchanged and that it is recent:

```
X-Beryllium-Timestamp: 1765526401
X-Beryllium-Signature: sha256=3f0a…(64 lowercase hex digits)
```

| Setting | Required | Meaning |
|---|---|---|
| `Beryllium:Rest:Seed` | yes | Shared secret: exactly 32 base32 characters (`A`–`Z`, `2`–`7`, no `=`), which is 20 bytes, or that seed encrypted with `Beryllium.exe --protect` (`cms:…`, recommended). All filters use it. Never written to the log. |

`X-Beryllium-Timestamp` is the Unix time in seconds when the attempt is sent. The signature is HMAC-SHA256, keyed with
the 20 bytes the seed decodes to, over the UTF-8 bytes of `{timestamp}.{deliveryId}.{rawBody}`: the timestamp header as
sent, the `X-Beryllium-Delivery-Id` header (lowercase GUID with hyphens) and the request body exactly as received. Each
attempt is signed just before it is sent, so a retry has a new timestamp and signature; the body and delivery id stay the
same. There is no `Authorization` header.

A receiver that verifies it should:

1. Read the raw body before parsing it (JSON parsed and written again would not match).
2. Compute the signature and compare it with the header in constant time (e.g. `CryptographicOperations.FixedTimeEquals`).
3. Refuse a timestamp more than a few minutes from its own clock (5 minutes is usual), and a signature it has already
   accepted within that window: that is a replay. Keep the clocks synchronised with NTP, but a few seconds of drift do not matter.
4. As before, ignore a `deliveryId` it has already handled: a retry is a new, valid request for the same change.

A receiver that answers `401` makes the event dropped like any other refusal, and the error in the log says to check the
seed and the clocks.

A .NET receiver can reference `Beryllium.API` (plain `net10.0`) and use the code the service signs with:
`BerylliumSignature.KeyFromSeed(seed)` turns the plain seed into the key, and
`BerylliumSignature.Verify(key, timestampHeader, signatureHeader, deliveryId, rawBody, DateTimeOffset.UtcNow, BerylliumSignature.DefaultTolerance)`
returns `Ok`, `Missing`, `Malformed`, `Mismatch` or `Skewed` (steps 2 and 3; the receiver still remembers the signatures
it accepted, to refuse replays). The header names are constants of the same class.

`appsettings.Development.json` contains the sample seed from Rubidium's README for local development; the shipped
`appsettings.json` leaves `Rest:Seed` empty. Set a new random seed for each
installation in the server settings file and give the same plain seed to the receivers. A missing or malformed seed, or
a `cms:` value the service account can't decrypt, stops the service at startup. To make a seed and encrypt it in
PowerShell:

```powershell
$a = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'; $b = [byte[]]::new(32); [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); $seed = -join ($b | ForEach-Object { $a[$_ % 32] })
$seed | C:\Services\Beryllium\Beryllium.exe --protect
```

Put the printed `cms:…` value in `Rest:Seed` and hand `$seed` to the receivers over a safe channel. The seed is a secret:
anyone who has it can sign requests. The signature does not hide the body; use `https://` URLs so changes can't be read off the network. Redirects (`3xx`)
are not followed; set `Url` to the final endpoint.

### Write-back

A receiver can answer an event with changes for Beryllium to make in eDirectory: a 2xx answer whose body is an LDIF
script (RFC 2849) of change records. Beryllium applies them in order, bound as the filter's `Account`, which therefore
needs a `Password`. Changes it makes as that account are not reported back to the same filter (*Loopback prevention*),
but other filters see them.

```
version: 1

dn: cn=jane,ou=users,o=org
changetype: modify
replace: title
title: Engineer
-
add: mail
mail: jane@xiam.local
-

dn: cn=jane,ou=users,o=org
changetype: modrdn
newrdn: cn=jane.doe
deleteoldrdn: 1
```

- **Script**: records are separated by blank lines; `version: 1` may come first; `#` starts a comment; long lines are
  folded with a leading space; `name:: ` takes a base64 value (binary values, or text starting with a space or `:`);
  lines end with `\n` or `\r\n`. Every record has a `dn` and a `changetype`: `add`, `delete`, `modify` (`add:`, `delete:`,
  `replace:`, each ended by `-`) or `modrdn`/`moddn` (`newrdn`, `deleteoldrdn`, optional `newsuperior`). Not supported, so
  refused: values from a URL (`name:< file:...`), `control:` lines, `increment:`, and content records without a
  `changetype`.
- **Answer**: UTF-8, at most 1 MB, `Content-Type` `text/plain`, `application/ldif` or `text/x-ldif`. A `204`, an empty
  body, or one of only blank lines, comments and `version: 1` means nothing to apply, and needs no signature.
- **Signed**: the receiver signs the answer exactly as Beryllium signs a request, with the same seed, over
  `{timestamp}.{deliveryId}.{rawAnswerBody}`, where `deliveryId` is the request's `X-Beryllium-Delivery-Id`, and sends
  `X-Beryllium-Timestamp` and `X-Beryllium-Signature` with it. `BerylliumSignature.Sign(key, deliveryId, body, DateTimeOffset.UtcNow)`
  in `Beryllium.API` gives both values. Beryllium checks the signature over the raw bytes before it parses anything, and
  refuses a timestamp more than 5 minutes from its clock. Only a holder of the seed can make Beryllium write, and a
  signed answer for one event is refused for any other.
- **All or nothing up front**: the whole script is checked first. An answer with a missing or wrong signature, another
  content type, more than 1 MB, a script that does not parse, or a filter `Account` without a `Password` has none of
  its records applied; the error names the cause (and for a script the record and line, e.g. "record 3 at line 14"),
  never a value. The event counts as delivered either way: it is not posted again.
- **Server down**: when eDirectory is unreachable or busy, or does not answer an operation within
  `Pool:OperationTimeoutSeconds`, Beryllium tries again from the first record not yet applied,
  waiting 1 s, doubling up to `Rest:MaxRetryDelaySeconds`, randomized by ±25 %, for as long as it takes; the event stays
  pending and the filter's later events (on the same worker) wait, so order is kept. A record whose answer was lost
  with the connection may already be applied; tried again, "already exists" for an add, "no such object" for a delete,
  "value exists" or "no such attribute" for a modify, and for a rename the old DN gone with the new one present, count
  as done. A stop meanwhile leaves the event pending: after a restart it is posted again and the receiver answers again,
  so make the records safe to apply twice where possible (`replace:` rather than `add:`). Write-back runs after the
  POST is over, so nothing that happens while writing back makes Beryllium post the event again.
- **Bind refused**: when eDirectory refuses the bind as the filter's `Account` (wrong or expired password, account
  locked), it is not tried again: the records not yet applied count as failed, an error names the account, and the
  event is done. For `Pool:BindPauseSeconds` after that, write-back does not bind as that account at all (its scripts
  fail at once with the same error), so retries from every worker cannot trip intruder detection and lock the account.
- **Refused by eDirectory**: any other LDAP error (no rights, schema violation, no such object, ...) is logged as an error
  with the record's number, line, DN, change type and the server's message, and counted as failed. The records after it
  are still applied, each on its own, so a record that depends on a failed one (a change to an entry whose add failed)
  fails as well and is logged too. The event is done when every record is applied or failed.

Connections are kept in a pool, per account (filters with the same `Account` share them and must give the same
password), so a write-back does not open, secure and bind a connection each time. An account has at most as many
connections as its filters have `Workers`, up to `MaxConnectionsPerAccount`. eDirectory, firewalls and load balancers
drop idle connections without telling the client, so a connection idle for `ValidateAfterSeconds` is checked with a root
DSE read before it is used, and one idle for `IdleTimeoutSeconds` is closed. A connection that breaks during a write is
closed, and the write goes on over a new one. The library sets no time limit on writes, so Beryllium does: an operation
with no answer within `OperationTimeoutSeconds` closes its connection and goes on over a new one, as for a broken one.

| Setting | Default | Meaning |
|---|---|---|
| `Pool:MaxConnectionsPerAccount` | `8` | most connections per account, 1 to 32 |
| `Pool:ValidateAfterSeconds` | `60` | idle time after which a connection is checked before use, 0 (always) to 86400 |
| `Pool:IdleTimeoutSeconds` | `300` | idle time after which a connection is closed, 1 to 86400 |
| `Pool:OperationTimeoutSeconds` | `30` | longest wait for eDirectory to answer one write-back operation, 1 to 3600 |
| `Pool:BindPauseSeconds` | `300` | after a refused bind, how long write-back does not bind as that account, 0 to 86400 |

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

The log holds DNs and attribute values, so keep the folder readable only by administrators and the service account. When run in a console (not as a service), lines also go to the console. If the `FileLogging` settings are invalid or the folder can't be written, the service doesn't start; that error happens before there is a log file, so it shows only on the console or in the Service Control Manager's error. Configuration errors found later (in `Beryllium`) are written to the log file.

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
| `beryllium.delivery.queue.depth` | up-down counter | `filter` | events waiting in memory for delivery |
| `beryllium.spool.pending` | up-down counter | `filter` | events in `pending.db` (as `--pending` shows; read at most every 5 s) |
| `beryllium.spool.poison` | up-down counter | `filter` | events in the `poison_events` table |
| `beryllium.rest.request.duration` | histogram (s) | `filter`, `outcome`, `http.response.status_code` | one POST attempt; outcome `success`, `retry` (408, 429, 5xx), `refused`, `timeout` or `error` (no connection) |
| `beryllium.rest.retries` | counter | `filter` | attempts made again after a failure (counted when the wait ends) |
| `beryllium.rest.dropped` | counter | `filter`, `http.response.status_code` | events dropped because the receiver refused them |
| `beryllium.delivery.lag` | histogram (s) | `filter` | from reading an event to delivering it, including time pending across restarts |
| `beryllium.ldap.pool.connections` | up-down counter | `account`, `state` | open write-back connections, `busy` or `idle` |
| `beryllium.ldap.pool.reconnects` | counter | `account`, `reason` | pooled connections found broken (`connection-error`) or dead after idling (`stale`) and replaced |
| `beryllium.writeback.records` | counter | `filter`, `change_type`, `outcome` | LDIF records from receivers: `applied` or `failed` |
| `beryllium.writeback.refused` | counter | `filter`, `reason` | answers none of whose records were applied: `unsigned`, `invalid-signature`, `content-type`, `too-large`, `invalid-ldif`, `no-password` |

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
directory; `spool.pending` growing for a filter (its receiver is down or slow); `spool.poison`, `rest.dropped`, `writeback.refused` or `writeback.records` with outcome `failed` above 0;
the `delivery.lag` 95th percentile above what the receivers expect.

## Install as a Windows service (elevated PowerShell)

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o C:\Services\Beryllium
New-Service -Name Beryllium -BinaryPathName "C:\Services\Beryllium\Beryllium.exe" `
  -DisplayName "eDirectory Change Monitor" -StartupType Automatic
Start-Service Beryllium
```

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
