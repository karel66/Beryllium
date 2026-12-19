# Handler Assemblies Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Filters name a handler assembly instead of a URL; all HTTP delivery code is removed.

**Architecture:** `Beryllium.API` gets the plugin contract. `Handlers/HandlerAssemblyLoader` loads each named assembly
into its own `AssemblyLoadContext` (host assemblies win) and creates the one handler type with `ActivatorUtilities`.
`Handlers/PluginFilterHandler` (replaces `RestHandler`) logs, calls the plugin through `ReceiverGate`, and applies a
returned LDIF script with `WriteBack`.

**Tech Stack:** .NET 10, `System.Runtime.Loader`, xUnit v3.

**Spec:** `docs/superpowers/specs/2026-12-19-handler-assemblies-design.md`

## Global Constraints
- CLAUDE.md style; CRLF, no final newline; `dotnet format --verify-no-changes` clean on new/changed files.
- No backwards compatibility: remove every `Url`, `Rest`, `Seed`, signing and payload reference (code, docs, config).
- `Beryllium.API` stays free of service dependencies (no Microsoft.Extensions references).
- Settings problems stop startup with a message naming `Beryllium:Filters:N:Assembly` / `Beryllium:Handlers:*`.

## Review Focus
- Assembly missing / not loadable / zero or two handler types → startup error naming the setting (loader tests).
- Plugin referencing `Beryllium.API` gets the host's copy (type identity) → loader test casts to the API interface.
- Plugin throws `TransientHandlerException` repeatedly then succeeds → one call per attempt, workers held (handler tests).
- Plugin returns script but WriterAccount has no password → error log + `writeback.refused{reason=no-password}`.
- Two filters naming the same assembly → one load context, two instances.

---

### Task 1: API contract
**Files:** Create `Beryllium.API/IDirectoryChangeHandler.cs`, `Beryllium.API/TransientHandlerException.cs`;
delete `RestEventPayload.cs`, `BerylliumSignature.cs`, `Base32.cs`, `Beryllium.Tests/RequestSignerTests.cs`, `Beryllium/Http/`.
**Produces:** `public interface IDirectoryChangeHandler { Task<string?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken); }`;
`public sealed class TransientHandlerException(string message, TimeSpan? retryAfter = null, Exception? inner = null) : Exception` with `TimeSpan? RetryAfter`.

### Task 2: Loader and settings
**Files:** Create `Beryllium/Handlers/HandlerAssemblyLoader.cs`; modify `Options/BerylliumOptions.cs`; create
`Beryllium.Tests.Plugin/` (class library: `SampleHandler`), `Beryllium.Tests/HandlerAssemblyLoaderTests.cs`.
**Produces:** `MonitoredSearch.Assembly` (string?); `HandlersOptions { string Path = "Handlers"; int MaxRetryDelaySeconds = 300; }`
at `BerylliumOptions.Handlers`; `HandlerAssemblyLoader(string baseDirectory)` with `Type Resolve(string assembly)`
(throws `HandlerLoadException` with the reason) and `string? Problem(string? assembly)`; filter validation uses it.
Tests: missing assembly; loads SampleHandler and it `is Beryllium.API.IDirectoryChangeHandler`; same name → same Type.

### Task 3: PluginFilterHandler
**Files:** Replace `RestHandler.cs` with `PluginFilterHandler.cs`, `LoggingFilterHandler` folded in; `IDirectoryChangeHandler.cs`
(service) → `IFilterHandler.cs`; `FilterHandlerFactory` creates plugin via loader + `ActivatorUtilities` (args: filter's
`IConfigurationSection`); metrics `beryllium.handler.duration{outcome}`, `beryllium.handler.retries`, `beryllium.handler.dropped`;
Startup drops HttpClient/RequestSigner; csproj drops `Microsoft.Extensions.Http`.
Tests (`PluginFilterHandlerTests`): delivered; transient retried with backoff and gate; other exception dropped;
script applied via WriteBack (FakeLdap); no WriterAccount → refused no-password; invalid LDIF → refused.

### Task 4: Test receivers and integration tests
`GroupMembershipResponder` implements the API interface (no HTTP/signature); integration tests use it directly.

### Task 5: Docs and config
README (Configure, handler section replacing Request signing, Write-back, Metrics), CLAUDE.md layout/invariants,
`Beryllium/appsettings.json`, `config/appsettings.json`, `--protect` hint, `docs/event-flow.d2`.
Verify: solution build 0 warnings; unit suite green.
