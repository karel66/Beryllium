# CLAUDE.md

Beryllium is a .NET 10 Windows service. It watches NetIQ/OpenText eDirectory through LDAP Event Services and hands each change to a handler class per driver, loaded from the .NET assembly the driver names (`HandlerAssembly`); the records a handler returns are written back to eDirectory. The full design (event flow, delivery guarantees, settings, install steps) is in `Beryllium/README.md`. Read the relevant README section before changing behaviour, and update it in the same change when behaviour or settings change.

## Layout

- `Beryllium/`: the service (`Microsoft.NET.Sdk.Worker`, `net10.0-windows`)
  - `Program.cs`: entry point and host setup; no exception leaves `Main`, and a start that fails ends through `ServiceStartFailure`, as a stop with a Windows error code (1610 for invalid settings), never as a crash, which recovery actions would restart in a loop. `Commands/`: the `--protect` (encrypt a password) and `--pending` (list spooled events) commands, one class each, and `--pause`/`--resume` (`ControlCommand`, which asks the running service over a named pipe, `ControlPipe`, that `ControlPipeServer` answers). `Startup.cs`: settings, logging, DI.
  - `Ldap/`: connections and TLS (`LdapConnectionFactory`), the write-back connection pool (`LdapConnectionPool`), the Monitor Events stream (`EdirEventStream`), the BER decoder (`BerReader`, `EdirEvents`), the `DN` helpers, `LdapErrors` (which errors are the connection's or worth a retry, and how the log names them), and `LdapWait` (the time limit for Novell calls, which block before they return a task and ignore the cancellation token). It does not depend on `Monitoring/`.
  - `Monitoring/`: `EventMonitor` (the hosted service: session and reconnect), `EventDispatcher` (hands each event to the drivers that take it, after the checks that concern all of them), `DriverPipeline` (one driver: which events it takes, matched on what the event carries, never by searching the directory, its handler, and its delivery workers, which it starts, stops and disposes), `EventClassifier` (maps an event to a change), `DeleteTracker` (the value removals that follow a delete or move), `UnnamedClassHold` (holds a new entry's first events, which name no class, until one does), `DriverWorker` (delivery workers), `SpoolCheckpoint` (an event's write-back in its `pending.db` row), `EventSpool`/`SpoolStore` (SQLite `pending.db`; `PendingEvent` is a row). The change types themselves are in `Beryllium.API`.
  - `Handlers/`: `HandlerAssemblyLoader` (loads a driver's `HandlerAssembly`, a full path, in its own `AssemblyLoadContext`, sharing only `Beryllium.API` and `Microsoft.Extensions.*` with the service, and finds the class the driver names, `HandlerClass`), `DriverHandlerFactory` (creates that class, passing the driver's config section; `HandlerConstructor` picks the constructor, and the settings validation checks it the same way), `HandlerControl` (pauses and resumes all handlers, so that their files can be replaced; the monitor gets every handler from it in a `PausableHandler`, where a worker with an event waits during a pause, and which alone disposes it, never during a call), `PluginDriverHandler` (logs the change, calls the plugin, retries `TransientHandlerException`, writes back), `RetryGate` (one retry gate per driver), `WriteBack` (applies the records a handler returns; they are saved with the event first, through `IWriteBackCheckpoint`, as `SavedRecord`s in `pending.db`, so a restart finishes the write-back without calling the handler again; `RecordWriter` applies one record and finds out whether it had been applied before), `IdGenerator` (issues IDs to handlers from policy entries in the directory; `IdPolicy` is their arithmetic). `IDriverHandler` is the internal interface the workers call.
  - `Backoff.cs`: the doubling, randomized waits shared by handler retries, write-back retries and reconnects.
  - `Options/` (`DriverOptions` is an entry in `Beryllium:Drivers`, with what it reports on in `FilterOptions`, its `Filter` section, and the web service its handler calls in `RestOptions`, its `Rest` section, which the service only checks, by the same rules as `RestSettings`; outside the settings, in the logs' `{Filter}` property, the metrics' `filter` tag, `pending.db` and `DirectoryChangeEvent.FilterName`, a driver goes by its older name, filter, which handlers, dashboards and stored events rely on), `Diagnostics/` (metrics, telemetry error log; the pipeline and the pool report to the metrics through `IQueueGauge`/`IPoolGauge`, so `Diagnostics/` depends on no other folder), `Logging/` (Serilog rolling files, how attribute changes read in the log, `AttributeChangeText`, plus a driver's own trace file, `DriverTraceFile`, which gets the lines tagged `{Filter}` with its name)
- `Beryllium.API/`: class library (`net10.0-windows`, no packages) that handler assemblies reference: `IDirectoryChangeHandler` (the plugin contract), `SourceChanges` (what a handler changes while it handles one event: the event's entry, and through it others (`SourceEntry`) and new ones (`NewSourceEntry`), with DirXML-like functions that collect the write-back), `TransientHandlerException` (ask for a retry), `IDirectoryReader` (read entries; the service's `Handlers/DirectoryReader` reads over the write-back pool as `WriterAccount` and never returns password values) with `DirectoryEntry` and `DirectoryReadException`, `IIdGenerator` (unique IDs from the policies under `IdPolicies:ContainerDn`) with `IdPolicyException`, and the types a change is reported as, `DirectoryChangeEvent` (with `DirectoryChangeType`, `AttributeChange`, `AttributeChangeKind`), and what a handler returns, `HandlerResponse` and the change records `AddEntry`, `DeleteEntry`, `ModifyEntry` and `RenameEntry` (with `EntryAttribute`, `AttributeModification`), in the folder `WriteBack/`. Namespace `Beryllium.API` for all of them, also those in `WriteBack/`: the folder only sorts the files, and another namespace would break every handler. Changing these types breaks handler assemblies built against the old ones. Keep the project free of service dependencies so that handlers can reference it.
- `Beryllium.Drivers/`: class library (`net10.0-windows`, references only `Beryllium.API` and the configuration abstractions) with `NullDriverBase`, an optional base class for handlers: a method per event type, which does nothing until overridden and gets a `SourceChanges`, and `CallRestAsync` to call a web service (`RestClient` decides what is tried again; bodies and queries are never in its messages; `RestSettings` reads the address, client certificate and pinned server certificate from the driver's `Rest` section). A handler assembly brings its own copy; the service must neither reference nor share it.
- `Beryllium.Tests/`: xUnit v3 on Microsoft.Testing.Platform (set in `global.json`). `Doubles/` holds the test doubles (handlers, factories, loggers, `FakeLdap`); use one of those before writing another. `Integration/` holds the live-directory tests; one that creates objects does it in a `LiveContainer`.
- `Beryllium.Tests.Plugin/`: a handler assembly (`EchoHandler` and others) the tests load from its own output folder (the test build notes the path, see `TestPlugin`). Nothing copies it to the service's folder; Development settings name it by its full path.
- `schema/`: LDIF files an administrator applies: the class of the ID policies and example policies. The service never changes the schema.
- `Directory.Packages.props`: the versions of all NuGet packages; a `PackageReference` names only the package. The Microsoft packages stay on the 10.0 line, like the target framework. `global.json` pins the SDK.
- `config/appsettings.json`: not in the repo. `dotnet run` reads it as the server settings file if you create it; don't commit it.

## Build and test

```
dotnet build Beryllium.slnx
dotnet test --solution Beryllium.slnx
dotnet format Beryllium.slnx --severity info            # apply the .editorconfig style
dotnet format Beryllium.slnx --severity info --verify-no-changes   # check it, as before a commit
```

All projects target `net10.0-windows`, so building and running need Windows (or the Windows targeting pack).

**Integration tests write to a live eDirectory.** `Beryllium/appsettings.Development.json` (copied next to the test exe) has `IntegrationTest:Enabled`, `CreateObjects` and `CleanupLeftovers` set to `true`, and points at the lab directory (xiam.local). Those tests create and delete `ou=beryllium-test-*` containers under `IntegrationTest:TempParentDn`; `NewUserIntegrationTests` creates a user in `ou=users,o=org` on every run and leaves it there. To run unit tests only, set `IntegrationTest__Enabled=false` and `IntegrationTest__CleanupLeftovers=false` in the environment. Without the lab and its certificate (the dev credentials are `cms:` values that decrypt only on the dev machine), the integration tests cannot pass.

## C# coding style

The project's `.editorconfig` defines the style, and all code follows it. This section summarizes it. Write new code this way, and run `dotnet format Beryllium.slnx --severity info` after changing code. The `dotnet_diagnostic.*.severity` lines at the end of `.editorconfig` raise the rules that are silent by default (`var`, `this.`, namespaces, braces, formatting) to suggestions, so that `dotnet format` applies them. Keep those lines.

Formatting
- 4 spaces, no tabs. CRLF line endings, no final newline.
- Allman braces: the opening brace goes on its own line for every construct. `else`, `catch` and `finally` start on a new line.
- Always use braces, even for single-statement `if`/`else`/`for`/`foreach`/`while`/`do`/`using`/`lock` bodies. This is mandatory: `.editorconfig` sets IDE0011 to `error`, and `Directory.Build.props` turns on `EnforceCodeStyleInBuild`, so code without braces does not build. A block may stay on one line (`if (x) { return; }`).
- Indent `case` labels and their contents. Labels are one level less than the current indentation.
- Spaces: after keywords in control flow (`if (`), after commas, after `;` in `for`, around binary operators, and around `:` in inheritance clauses. No space after a cast, and none inside parentheses or square brackets.
- When wrapping, put operators at the beginning of the line.

Namespaces and usings
- Block-scoped namespaces (`namespace X { ... }`). The namespace matches the folder.
- `using` directives go outside the namespace, `System.*` first, with a blank line between groups. Prefer the simple `using var x = ...;` statement.
- No file header.

Types and members
- Explicit types instead of `var`, also for built-in types and when the type is apparent. Use target-typed `new()` where the type is apparent.
- Use language keywords (`int`, `string`), not BCL names (`Int32`, `String`), including for member access (`string.Empty`).
- Qualify fields and properties with `this.`. Don't qualify methods or events.
- Always write accessibility modifiers, except on interface members. Modifier order: `public private protected internal file static extern new virtual abstract sealed override readonly unsafe required volatile async`.
- Prefer primary constructors, `readonly` fields, readonly structs and struct members, `static` lambdas and local functions, and `System.Threading.Lock` for locks.
- Expression bodies (`=>`) for properties, indexers, accessors and lambdas. Block bodies for methods, constructors, operators and local functions.
- Prefer top-level statements in program entry files.

Expressions
- Pattern matching over `as` + null check or `is` + cast. Use `is null`/`is not null`, `not` patterns, extended property patterns and switch expressions.
- Collection expressions (`[a, b]`), object and collection initializers, `??`, `?.`, `?.Invoke` for delegates, throw expressions, compound assignment, index and range operators (`^1`, `a[1..]`), and `"..."u8` UTF-8 literals.
- Conditional expressions over `if` for simple assignments, and for a return that picks between two values. Don't chain them (`a ? x : b ? y : z`): use guard `if` statements or a switch expression. `.editorconfig` turns the conditional-return preference off, because `dotnet format` would fold guards back into chains. Simplify boolean expressions and interpolations.
- Use `default`, not `default(T)`, and inline `out` variable declarations. Deconstruct tuples, use named tuple elements, and swap with tuples.
- Parentheses for clarity around arithmetic, relational and other binary operators. Avoid unnecessary ones elsewhere.
- Discard unused values with `_`. Remove unused parameters.
- Use `HashCode.Combine` for hash codes, and method groups instead of lambdas that only forward their arguments.

Naming
- PascalCase for types, methods, properties and events. Interfaces begin with `I`.

## Conventions

- Nullable on, implicit usings. Classes and records are `sealed`. Internal types are reached by tests through `InternalsVisibleTo`.
- XML doc comments explain *why* in plain sentences (what eDirectory actually does, what fails otherwise). Keep that style, and keep comments accurate when code changes.
- Test names are sentences with underscores (`Parent_and_FirstRdn_preserve_escaped_commas_and_trailing_spaces`). Time-dependent code takes a `TimeProvider`, and tests use `FakeTimeProvider`.
- Settings are validated at startup: an invalid value stops the service with a message naming it, rather than falling back silently. So does a key that is no setting: `SettingsValidator` takes the names from the public setters of the options classes, so a new option needs no list. Each options class checks itself (`Problems()`). New settings follow that pattern, get a default in `Beryllium/appsettings.json` (a list stays empty there, with its default in `BerylliumOptions`: files merge lists by position, so a server could not remove shipped items), and are documented in the README.
- Facts about eDirectory's wire format are verified against a real server and recorded under "What was verified" in the README. Don't assume they match Novell's documentation or source.

## Invariants to preserve

- Delivery is at least once. An event is committed to `pending.db` before it is queued and deleted only after the handler returns. `DeliveryId` is stable across retries and restarts. `EventId` is not unique.
- An entry's events are always delivered in order: one event reader and one worker per entry DN (a rename or move follows the new DN). Drivers never block each other.
- Values of password attributes (`PasswordAttributes`) are never reported, logged or spooled. Passwords are never logged.
- Changes made by `WriterAccount` are dropped for all drivers (loopback prevention).
- Write-back records are applied only from the response the driver's handler returns, and only as `WriterAccount`, the one account of the write-back pool. Values from the records are never logged: the service names a record by number, DN and change type.
- An ID is recorded in its policy before it is returned, by a modify that deletes the last ID that was read; never by a replace, which would let two callers take the same number. Issued IDs are not logged.
- Handler assemblies share `Beryllium.API` and `Microsoft.Extensions.*` with the service (the host's copy wins, and a handler built against newer ones does not load), so the contract types are the same; everything else they load is their own, even when the service has a copy. Only `TransientHandlerException` is retried; any other exception drops the event, unless the call was being cancelled (a stop or a pause).
- A pause must be able to unload the handler assemblies. Nothing outside a handler may keep a reference to it, its types or its exceptions: no static cache or container service keyed by its type (`ILogger<T>` is made with `ILoggerFactory`), and no local of an async method that waits during a pause. Otherwise its files stay locked. The one exception is a handler with a mixed (C++/CLI) library, whose context .NET does not allow to be collectible; the pause reports it.
- All LDAP traffic uses `Novell.Directory.Ldap.NETStandard`, not `System.DirectoryServices.Protocols`, which cannot receive Monitor Events' intermediate responses.

## Secrets

Never commit real hosts, passwords or certificate thumbprints for production. Per-server values belong in the server settings file (`C:\Services\config\appsettings.json`), which is not in the repo. Passwords are stored as `cms:` values from `Beryllium.exe --protect`.
