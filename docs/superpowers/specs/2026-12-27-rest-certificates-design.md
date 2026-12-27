# Certificates for REST calls: design

Status: approved in conversation and built 2026-12-27. Size: small. Extends `2026-12-26-rest-calls-design.md`.

## Intent

A handler's REST calls log in to the service with a client certificate (mutual TLS), set up in the filter's settings instead of in each
handler's code.

## Design

- `RestSettings.Read(settings)` reads the filter's `Rest` section: `Target`, `ClientCertificateThumbprint` and `TrustedCertificateThumbprint`.
  A handler passes it to the new constructor of `NullDriverBase`. The constructor without it stays, so existing handlers work as before.
- The client certificate is in `LocalMachine\My` or `CurrentUser\My`, and its private key is opened when the handler is created. A handler
  can also pass a certificate of its own.
- The service's certificate must be one Windows trusts, or the pinned one, as for LDAP. No setting turns the check off.
- Whatever is wrong with the settings stops the service at startup: also a thumbprint with an `http://` address, where no certificate is
  shown or checked, and an unknown name in `Rest`, since a misspelt thumbprint would leave a check out without a word.
- A `Target` with a user name, password, query or fragment is refused as well: .NET would leave them out of every call.
- With certificates, a call to a whole `http://` address is refused before anything is sent. The event is dropped, since it would fail each time.
- The url of a call is added to `Target` even when it starts with "/", which .NET would put in place of its path. Handlers without `RestSettings` keep .NET's rule.
- An expired client certificate does not stop the start, which would lose the events of all filters: its calls fail and are tried again.
- A refused certificate, on either side, is a `TransientHandlerException` like any failed connection. The message has the reason.

## Approaches

- **TOTP codes as in the Rubidium project** (proposed first): not chosen by the user, who wanted a client certificate instead.
- **`SslOptions.ClientCertificates`**: not used. .NET sends no certificate, without an error, when none matches the issuers the service names.
- **Naming the certificate by its subject** instead of the thumbprint: not chosen. A renewed one would be found by itself, but so would a wrong one of that name.

## Not included

Certificates from files in the settings, and checking whether a certificate was revoked.
