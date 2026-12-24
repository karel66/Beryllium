# ID generator for handlers: design

**Intent.** A handler asks for the next ID of a named policy (`wfid` → `WFID10000042`) and writes it to the entry in the records it returns, so that new entries get unique IDs without the NetIQ ID Provider driver.

**Decided with the user (2026-12-24).** The policies are eDirectory objects like NetIQ's, directly under `o=Beryllium`, with a class and attributes (`beryl-idPol*`) of our own. Only Beryllium issues IDs from them: the driver is retired or uses other policies.

## Approaches

| Option | Trade-off |
|---|---|
| **A. NetIQ-style policy objects in eDirectory (picked)** | The numbers of existing policies can be copied, and the counter survives a reinstall. Needs a schema extension and rights for `WriterAccount`. |
| B. A counter in a local SQLite file | Simple and fast, but losing or restoring the file could issue the same IDs again. |
| C. Highest ID in use plus one | Nothing to store, but needs searches, can give the same ID to two callers, and reuses deleted IDs. |

## What a policy holds

One object of class `berylliumIdPolicy` per policy, directly under one container (`o=Beryllium` by default), named by `cn`. All attributes are single-valued and mean the same as NetIQ's `DirXML-idPol*` ([NetIQ schema](https://www.netiq.com/documentation/idm45drivers/idprovider/data/bccfz4h.html)).

| Attribute | Use |
|---|---|
| `beryl-idPolLastID` | last ID issued; the only one Beryllium writes. Missing = none issued yet, so the next is the minimum |
| `beryl-idPolMin`, `beryl-idPolMax` | range, both required |
| `beryl-idPolPrefix` | put before the number; optional |
| `beryl-idPolFill` | `TRUE`: zeros on the left up to the number of digits of the maximum, the prefix not counted |
| `beryl-idPolArea`, `beryl-idPolAreaEI` | numbers and ranges (`10,100,5000-10000`) that are left out, or with `AreaEI` `TRUE` the only ones issued. A blank list restricts nothing |

## Behaviour

- **No duplicates.** One LDAP modify deletes the last ID that was read and adds the new one. If another caller was first, the delete fails, and Beryllium reads the policy again. The first ID of a policy is a plain add, which fails when a value is there already.
- **Permissive servers.** With the server option `ldapPermissiveModify` on, eDirectory takes a stale update for done, and two callers could get one number. Before its first ID, the service sends an update that must be refused; if it is accepted, no ID is issued and the change waits. (Found in review.)
- **Lost answer.** When a modify gets no answer, the policy is read again and the next number taken. A number may be skipped, never issued twice.
- **Gaps are normal.** A change handed over again takes a new ID, so a handler first reads whether the entry has one.
- **Waits and is retried** (`TransientHandlerException`): directory down or busy, refused bind, range used up. The last one waits for an administrator to raise the maximum, instead of dropping the creation of a user. While it waits, the filter's other changes wait too.
- **Permanent** (`IdPolicyException`, drops the change like any other exception): no such policy, no rights, unusable values.
- **Startup.** The service stops when a handler takes `IIdGenerator` and `Beryllium:IdPolicies:ContainerDn` is blank or the `WriterAccount` password is missing, or when `ContainerDn` is not an LDAP DN. The policies themselves are not read at startup, since the directory may be down then.

## Left out

RMI, NetIQ's client list (`DirXML-idPolAccessControl`, `DirXML-idPolACL`: eDirectory rights decide), creating policies or schema from the service (the user applies the files in `schema/`), returning unused IDs, and checking that an ID is not already used elsewhere.

## Limits

- `Host` must name one eDirectory server, not a load balancer or alias, and everything that issues from a policy must use it. Replicas synchronise with a delay, so two servers could each accept a change to the same last ID.
- NetIQ's pages do not give the padding width or how the last ID is stored, and the lab has no policy to compare with. Compare one before taking over a policy the driver has used with Fill.

## Checked in the lab (2026-12-24, schema read only)

NetIQ's schema is installed, and all its attributes are single-valued. A policy is a `DirXML-idPolicy` (only `cn` is required, and names it). It can be created only in a `DirXML-idPolicyContainer`, which can be created only under a `DirXML-Driver` or `DirXML-DriverSet`. There were no policies yet.

So `cn=wfid,o=Beryllium` is not possible with NetIQ's class. The user chose a class of our own that may be created under an organization or organizational unit over an empty driver set that only holds a policy container. Cost: every tree needs `schema/id-policy-schema.ldif` first. It first used NetIQ's attributes; on 2026-12-24 the user had them renamed to `beryl-idPol*`, so Identity Manager's schema is no longer needed.

## Calls made while writing this up

- A policy name is refused when it is blank, starts or ends with a space, or holds one of `, + " \ < > ; = #`, so it cannot change the DN that is read.
- No lock inside the service. The modify alone keeps IDs unique, and a lock would let one filter hold up another.
- The log names the policy, not the ID, as values bound for write-back are never logged.
