# Regular bridge SDK source

This directory is local to the regular bridge. Its import commit contains
the unmodified runtime sources, protobuf definitions, module declaration and
[Apache-2.0 license](LICENSE) from `github.com/nknorg/nkn-sdk-go` v1.4.8.
No examples, tooling or other modules are vendored here.

Upstream module checksum: `h1:FDrciYYJNQ4gKkAVw/N6cL4JcLVYDzi1UofjXFJL3fw=`.
The bridge's version-specific `replace` builds **this source**, so the upstream
checksum alone does not verify local modifications. Review those against the
import commit, and retain the license when packaging. Do not select this
replacement in the Tuna sidecar.

## nLink modifications since `afc00e99`

- `config.go`, `client.go`: opt into paired `getwssaddr` / `wss` with
  ordinary certificate validation, including HTTPS for a returned node RPC.
  The caller still selects the seed RPC independently.
- `client.go`: let the reconnect worker exit on initial connection failure
  when the SDK cannot return a client to its owner.
- `client.go`, `multiclient.go`: bind discovery, upgrade, outstanding socket
  I/O, retry waits and shutdown to the owning lane. Base startup success on
  an installed client, cancel unfinished sibling dials and wait for their
  constructors to leave before closing. Synchronize node and block-hash reads.
- `client.go`, `multiclient.go`, `error.go`: expose registered subclients
  and signal readiness changes. Bind registration, challenges, reconnects
  and writes to the original socket. Snapshot the node RPC across reconnect.
- `multiclient.go`: claim each received message ID atomically across
  subclients, before publication to the existing SDK queue.
- `rpc.go`: disable idle keep-alives on single-use transports. No subsequent
  RPC can reuse a previous call's private transport.
- `client.go`: reject missing or null control fields without terminating
  the bridge or treating an incomplete reply as a registration.
