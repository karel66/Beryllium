# REST calls in NullDriverBase: design

Status: approved in conversation and built 2026-12-26. Size: small.

## Intent

A handler that passes changes on to a web service should not have to write its own HTTP client handling, or decide for each error
whether the event is tried again.

## Design

- `CallRestAsync(method, url, body, ct)` ignores the answer; `CallRestAsync<T>(...)` reads it as JSON. The body is sent as JSON, or left out when null.
- One `HttpClient` per handler, made at the first call by the virtual `CreateHttpClient` (address, login, timeout), shared by the
  workers and disposed with the handler. So `NullDriverBase` is `IAsyncDisposable`; a handler's own cleanup goes in `DisposeHandlerAsync`,
  and a `Dispose` of its own is called too, since the service calls only `DisposeAsync` when there are both.
- `TransientHandlerException` for no connection, a timeout, 408, 429, 502, 503 and 504, with the `Retry-After` of the answer.
- `HttpRequestException` with the status for any other, which drops the event unless the handler catches it. Redirects are such a status: .NET would
  send a POST on as a GET without its body, and that one's success would count.
- An answer whose charset .NET does not know is read as UTF-8. `System.Net.Http.Json` is not used, since it does not work with a
  handler that brings its own `System.Text.Json`.
- Messages name the method, the address without user name, password and query, and the status, never a body.
- A handler that made such a call with its own classes still unloads at a pause (tested).

## Approaches

- **Status 500** (decided by the user): drops the event. Trying again would let one event that always fails hold up its filter for good.
  The cost: an event is lost when a service answers 500 during a short outage; such a handler can catch it and throw `TransientHandlerException`.
- **An `HttpClient` from the service** (like `IDirectoryReader`): not chosen. It would make HTTP part of the contract between service and handlers.

## Not included

Request headers per call, other formats than JSON, and retries within a call.
