# Ruse 0.9.30

Ruse 0.9.30 puts a passcode back in front of LAN text chat. A link still
remembers the address it last used, but only peers that know the host's
passcode can connect.

## Text chat

- **The host sets a passcode.** Enter 4-64 characters before **Host text**,
  or leave the field blank to generate an eight-character code. The host sees
  the passcode in the waiting panel and can copy it with the address.
- **The guest must enter it.** A peer without the passcode is rejected before
  any message can be sent, and sees "The passcode was rejected."
- **The passcode is not sent in clear.** The host sends a random nonce, both
  sides derive a proof with PBKDF2-HMAC-SHA256 (150,000 iterations) over the
  passcode and nonce, and the host verifies it in constant time. The host also
  proves that it knows the passcode, so a guest cannot be tricked by a
  different host on the same address.
- The passcode is shown only on the hosting machine. It is not written to the
  session or preset, and a guest's chat state does not contain it.
- The last peer address is still written back to the link and restored with
  the session, so voice and text stay pointed at the same machine.
- Text remains plain and unencrypted after the handshake, and the connection
  is still one-to-one and LAN only.
- The chat protocol version is now 3: both ends must run 0.9.30. 0.9.29 had
  no passcode, so it cannot connect to this build.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 92/92 (Vitest) and TypeScript with no errors.
- Chat loopback check: 30/30, including a rejected empty or short passcode, a
  rejected wrong passcode, deterministic role-separated proofs, a hidden guest
  passcode, automatic generation, a fake host with the wrong proof, a rejected
  second guest and clean shutdown.
