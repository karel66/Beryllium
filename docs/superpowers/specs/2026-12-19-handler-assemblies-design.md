# Filter handlers from assemblies instead of REST

## Intent
Receivers run in-process as handler assemblies instead of separate web endpoints with a shared signing secret.
Each filter names an assembly; Beryllium loads it and calls it for every change. All HTTP delivery code goes.

## Goals
- `Filters:N:Assembly` (an assembly name, e.g. `Acme.Handlers`) replaces `Filters:N:Url`. Required.
- Plugin contract in `Beryllium.API`: `IDirectoryChangeHandler.HandleAsync(DirectoryChangeEvent, CancellationToken)`
  returns `Task<string?>`: an LDIF script to write back as `WriterAccount`, or null/empty for nothing.
- `TransientHandlerException` (in `Beryllium.API`, optional `RetryAfter`): the service retries the event with the
  existing per-filter gate and backoff, holding the filter's workers. Any other exception: logged, event dropped.
- Write-back as today (`WriteBack`, `LdifParser`, the pool), minus content-type, size and signature checks.

## Non-goals / removed
- HTTP posting, `RestHandler`, `RequestSigner`, `Http/`, the named HttpClient, `Microsoft.Extensions.Http`.
- `Rest` settings section (Seed, TimeoutSeconds). `Rest:MaxRetryDelaySeconds` becomes `Handlers:MaxRetryDelaySeconds`.
- `RestEventPayload`, `BerylliumSignature`, `Base32` in `Beryllium.API`. No backwards compatibility (no old deployments).

## Loading (builder's calls, stated)
- Setting `Handlers:Path` (default `Handlers`, relative to the exe folder). The assembly is
  `<Path>/<Assembly>/<Assembly>.dll`, else `<Path>/<Assembly>.dll`.
- One `AssemblyLoadContext` per assembly (shared by filters naming the same one). Host wins: an assembly the service
  itself can load (Beryllium.API, Microsoft.Extensions.*, framework) comes from the default context, so contract types
  match; anything else comes from the plugin's folder via `AssemblyDependencyResolver`.
- The assembly must have exactly one public, non-abstract class implementing `IDirectoryChangeHandler`; created with
  `ActivatorUtilities`, so its constructor may take `ILogger<T>`, `TimeProvider`, `IConfiguration` and the filter's own
  `IConfigurationSection` (`Beryllium:Filters:N`, so plugins can keep their own settings there). One instance per filter
  per monitoring session, called from all the filter's workers; disposed with the session if disposable.
- Settings validation at startup checks that the assembly exists, loads, and has exactly one handler type.

## Service side
- Internal `IFilterHandler` (old internal `IDirectoryChangeHandler`, used by `FilterWorker`/tests).
- `PluginFilterHandler : IFilterHandler`: logs the change (old `LoggingFilterHandler`), calls the plugin through the
  `ReceiverGate`, then applies a returned script with `WriteBack`. No script and no WriterAccount password → error log.
- Metrics: request metrics become handler-call metrics where they map; HTTP status tags go.

## Tests
- `GroupMembershipResponder` becomes a plugin `IDirectoryChangeHandler` (no HTTP, no signature).
- A small `Beryllium.Tests.Plugin` class library, copied into the test output `Handlers` folder, tests the loader.
