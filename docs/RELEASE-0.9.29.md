# Ruse 0.9.29

Ruse 0.9.29 simplifies the LAN text chat: connecting needs only the host
address, and a network link remembers the address it last used.

## Text chat

- **No pairing code.** Enter the host address and press **Connect text**.
  The host accepts the first peer that connects and the two sides exchange
  names and addresses directly.
- **The last address is remembered.** A completed connection writes the
  actual peer address back to the network link, so voice and text point at
  the same machine. The address is stored in the session and preset and is
  restored on the next launch.
- A hosted link adopts the guest address once somebody connects, which makes
  the combined voice/text node two-way without retyping the IP.
- Chat stays one-to-one and LAN only. Messages are plain text and are not
  encrypted, so anyone who can reach the port can connect and read them.
- The chat protocol version was bumped: both ends must run 0.9.29. Older
  builds still expect the pairing challenge and will not connect.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 92/92 (Vitest) and TypeScript with no errors.
- Chat loopback check: 19/19, including a code-free connection, peer
  addresses, a rejected second guest and clean shutdown.
