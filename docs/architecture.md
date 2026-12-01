# LuminNet architecture

[简体中文](architecture.cn.md)

## Service interfaces

An interface deriving from `IRpcService` generates a typed client and an immutable dispatch table bound to the listener. A connection may bind a different table to accept reverse calls. The table probes contiguous slots and checks the whole operation code. Positional record structs of fixed-width scalars are encoded field by field. Small direct plaintext TCP frames with fixed payloads up to 256 bytes encode into stack storage and enter the connection's send batch without renting a serializer writer.

An idle handler decodes a complete payload directly from the reader's window. Fragmented payloads, queued handlers and forwarded frames retain separate storage. Pending RPCs use a session-local linear-probing table with full IDs and backward-shift deletion. Typed results cache their write and reply callbacks in pools shared by completion threads. A successful call releases the receive buffer and RPC slot before resuming the caller.

## Attribute-based protocols

Each protocol assembly owns its generated dispatch and codec adapters. Up to eight handlers use a direct switch. Larger dispatch tables use compile-time bucket boundaries and sorted opcodes, then call a strongly typed decoder for the selected handler. The decoder checks payload consumption. Short wire names determine opcodes. The generator reports collisions as `LUMIN010`. [Wire format and migration](protocol.md)

Protocol endpoints that consume models from another assembly use LuminPack assembly attributes to generate the necessary readers and writers locally. The optional IDE fixes are shipped with the generator. [Diagnostics and code fixes](diagnostics.md)

## Read and write ownership

TCP, binary WebSocket, and KCP share a buffered reader that decodes v2 framing. A handler can retain the decoded request throughout its asynchronous work. Release references to the pooled request and its mutable children when the handler completes. Generated calls can deserialize into an existing reply object. Each in-flight call needs its own destination. Server response classes opt into pooling through `ILuminNetResettable`.

The encoder reserves frame header space and writes the payload into a pooled buffer. Plaintext TCP batches waiting small frames. Large sends hold a borrowed buffer until the socket write completes. TCP TLS, KCP, and WebSocket paths return the writer after sending.

## Scheduling and forwarding

Per-session handlers run in arrival order by default. The reader can still route replies and heartbeats while a handler awaits. Bounded waiting frames and rented buffers protect the handler queue. A full queue rejects new RPC requests and closes the session on one-way overflow. RPC response deadlines begin after writing the request. [Limits and deployment](../SECURITY.md)

A forwarding-only Gate resolves the destination session by alias, assigns a backend RPC ID, and relays the payload after writing a new header. When the backend replies, the Gate restores the client RPC ID. An authorization callback can filter by session and requested alias.
