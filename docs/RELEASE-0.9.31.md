# Ruse 0.9.31

Ruse 0.9.31 encrypts the LAN text chat. The passcode still decides who may
connect; the encrypted channel keeps the conversation private after that.

## Chat encryption

- Each chat session derives two direction-specific AES-256-GCM keys with
  HKDF-SHA256 from the verified client/host proofs and the per-connection
  nonce. The passcode itself is still never sent, even during the handshake.
- Every frame after the handshake is encrypted and authenticated. A peer that
  sends plaintext, or a tampered frame, is rejected and the link closes.
- TCP preserves order, so a 96-bit counter is enough for the per-direction
  nonce and never repeats inside a session.
- The protocol is now version 4: both ends must run 0.9.31. 0.9.30 and older
  cannot connect to this build.

## Using it over the internet

Chat is encrypted, but **voice is still unencrypted UDP**. Do not expose the
voice port to the internet without a VPN or tunnel.

Direct IP works only when the host is actually reachable:

- A public IPv4 address with router port forwarding for TCP 7895 (text) and
  UDP 7890 (voice), plus a Windows Firewall rule for Ruse.
- Or global IPv6 addresses with the firewall open on both machines.
- Most home ISPs use CGNAT, where inbound IPv4 port forwarding cannot work.
- A DHCP public address changes; you would need DDNS.
- Anyone who can reach the chat port can try the passcode. The PBKDF2 proof
  and 400 ms rejection delay slow guessing, but do not make a weak passcode
  safe on the open internet.

The reliable “easy” path is a VPN or tunnel such as Tailscale, ZeroTier or
WireGuard, which also protects the voice path. A relay/NAT-traversal mode is
on the backlog rather than pretending direct IP is plug-and-play.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 92/92 (Vitest) and TypeScript with no errors.
- Chat loopback: 34/34, including cipher round-trip, tamper rejection, a
  rejected plaintext frame, a fake host with the wrong proof, passcode
  rejection, automatic generation and clean shutdown.
