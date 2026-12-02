using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ruse.App;

/// <summary>Loopback-only chat check for --chat-test; no network or UI needed.</summary>
internal static class ChatSelfTest
{
    private static readonly JsonSerializerOptions TestJson = new(JsonSerializerDefaults.Web);

    public static string Run()
    {
        var checks = new List<string>();
        bool pass = true;

        void Check(string name, bool condition)
        {
            checks.Add((condition ? "PASS " : "FAIL ") + name);
            pass &= condition;
        }

        using var host = new ChatService();
        using var wrong = new ChatService();
        using var guest = new ChatService();
        using var second = new ChatService();
        using var generated = new ChatService();
        using var empty = new ChatService();
        const string passcode = "lan-pass-42";
        try
        {
            bool emptyRejected = false;
            try
            {
                empty.Join("Empty", "127.0.0.1", ChatService.DefaultPort, "");
            }
            catch (ArgumentException)
            {
                emptyRejected = true;
            }

            Check("empty passcode is rejected before connecting", emptyRejected);

            bool shortRejected = false;
            try
            {
                empty.Host("Empty", 0, loopbackOnly: true, "abc");
            }
            catch (ArgumentException)
            {
                shortRejected = true;
            }

            Check("a short host passcode is rejected", shortRejected);

            string proof = ChatPasscode.ClientProof("test-nonce", passcode);
            Check("the passcode proof is deterministic",
                proof == ChatPasscode.ClientProof("test-nonce", passcode));
            Check("client and host proofs differ",
                proof != ChatPasscode.HostProof("test-nonce", passcode));
            Check("the expected proof matches", ChatPasscode.Matches(proof, proof));
            Check("a wrong proof does not match", !ChatPasscode.Matches(proof, "wrong"));

            string hostProof = ChatPasscode.HostProof("test-nonce", passcode);
            using (var sender = ChatCipher.Create(proof, hostProof, "test-nonce", host: false))
            using (var receiver = ChatCipher.Create(proof, hostProof, "test-nonce", host: true))
            {
                byte[] plain = Encoding.UTF8.GetBytes("encrypted hello");
                byte[] sealedFrame = sender.Encrypt(plain);
                Check("encrypted frames decrypt on the peer",
                    receiver.Decrypt(sealedFrame).SequenceEqual(plain));
            }

            using (var sender = ChatCipher.Create(proof, hostProof, "test-nonce", host: false))
            using (var receiver = ChatCipher.Create(proof, hostProof, "test-nonce", host: true))
            {
                byte[] plain = Encoding.UTF8.GetBytes("encrypted hello");
                byte[] tampered = sender.Encrypt(plain);
                tampered[^1] ^= 1;
                bool tamperRejected = false;
                try
                {
                    receiver.Decrypt(tampered);
                }
                catch (CryptographicException)
                {
                    tamperRejected = true;
                }

                Check("tampered frames are rejected", tamperRejected);
            }

            host.Host("Host", 0, loopbackOnly: true, passcode, "host-node");
            ChatStateDto hostState = WaitFor(
                host, state => state.Hosting && state.Port > 0, "host start");
            Check("host listens on a local port", hostState.Port > 0);
            Check("host reports its owner node", hostState.OwnerNodeId == "host-node");
            Check("host reports its passcode", hostState.Passcode == passcode);
            Check("host allows its owner to reconnect",
                !host.IsOwnedByAnotherNode("host-node"));
            Check("host rejects another node while active",
                host.IsOwnedByAnotherNode("guest-node"));

            wrong.Join("Wrong", "127.0.0.1", hostState.Port, "not-the-passcode");
            ChatStateDto wrongState = WaitFor(
                wrong, state => !state.Active && state.Error != null, "wrong passcode");
            Check("wrong passcode is rejected",
                !wrongState.Connected &&
                wrongState.Error?.Contains("passcode", StringComparison.OrdinalIgnoreCase) == true);

            WaitFor(host, state => !state.Connected, "host ready after rejection");
            guest.Join("Guest", "127.0.0.1", hostState.Port, passcode, "guest-node");
            ChatStateDto connectedHost = WaitFor(
                host, state => state.Connected, "host connected");
            ChatStateDto connectedGuest = WaitFor(
                guest, state => state.Connected, "guest connected");
            Check("the correct passcode connects both peers",
                connectedHost.PeerName == "Guest" && connectedGuest.PeerName == "Host");
            Check("both peers report the remote address",
                connectedHost.PeerAddress == "127.0.0.1" &&
                connectedGuest.PeerAddress == "127.0.0.1");
            Check("the guest does not expose the passcode",
                connectedGuest.Passcode.Length == 0);
            Check("guest reports its owner node", connectedGuest.OwnerNodeId == "guest-node");

            second.Join("Second", "127.0.0.1", hostState.Port, passcode, "second-node");
            ChatStateDto secondState = WaitFor(
                second, state => !state.Active, "second guest rejection");
            Check("host rejects a second guest",
                !secondState.Connected && host.Snapshot().Connected);

            Check("host sends text", host.TrySend("hello from host") == null);
            Check("guest sends text", guest.TrySend("hello from guest") == null);
            ChatStateDto hostMessages = WaitFor(
                host, state => state.Messages.Count >= 2, "host messages");
            ChatStateDto guestMessages = WaitFor(
                guest, state => state.Messages.Count >= 2, "guest messages");
            Check("received text round-trips",
                hostMessages.Messages.Any(message => message.Text == "hello from guest" && !message.Mine) &&
                guestMessages.Messages.Any(message => message.Text == "hello from host" && !message.Mine));
            Check("sent text is marked as mine",
                hostMessages.Messages.Any(message => message.Text == "hello from host" && message.Mine) &&
                guestMessages.Messages.Any(message => message.Text == "hello from guest" && message.Mine));
            Check("message history keeps the newest entries",
                hostMessages.Messages[^1].Text == "hello from guest" &&
                guestMessages.Messages[^1].Text == "hello from host");
            Check("whitespace messages are ignored",
                host.TrySend("   ") != null);
            Check("oversized messages are rejected",
                host.TrySend(new string('x', 4001)) != null);

            string unicode = new string('界', 4000);
            Check("unicode text is accepted", host.TrySend(unicode) == null);
            ChatStateDto unicodeGuest = WaitFor(
                guest, state => state.Messages.Any(message => message.Text == unicode), "unicode message");
            Check("unicode text round-trips",
                unicodeGuest.Connected &&
                unicodeGuest.Messages.Any(message => message.Text == unicode && !message.Mine));

            host.Stop();
            ChatStateDto stoppedHost = WaitFor(
                host, state => !state.Active, "host stop");
            Check("stopping the host closes the session",
                !stoppedHost.Hosting && !stoppedHost.Connected);
            WaitFor(guest, state => !state.Active, "guest disconnect");
            Check("guest leaves when the host stops",
                !guest.Snapshot().Active && !guest.Snapshot().Connected);

            generated.Host("Generated", 0, loopbackOnly: true);
            ChatStateDto generatedState = WaitFor(
                generated, state => state.Hosting && state.Port > 0, "generated passcode");
            Check("a blank passcode generates an eight-character code",
                generatedState.Passcode.Length == 8 &&
                generatedState.Passcode.All(character =>
                    "ABCDEFGHJKLMNPQRSTUVWXYZ23456789".Contains(character)));
            generated.Stop();

            using var fakeListener = new TcpListener(IPAddress.Loopback, 0);
            fakeListener.Start();
            int fakePort = ((IPEndPoint)fakeListener.LocalEndpoint).Port;
            Task fakeHost = Task.Run(async () =>
            {
                try
                {
                    using TcpClient client = await fakeListener.AcceptTcpClientAsync();
                    using NetworkStream stream = client.GetStream();
                    await WriteTestFrameAsync(stream, new
                    {
                        type = "challenge",
                        protocol = ChatService.ProtocolVersion,
                        nonce = "test-nonce",
                    });
                    using JsonDocument hello = await ReadTestFrameAsync(stream);
                    await WriteTestFrameAsync(stream, new
                    {
                        type = "welcome",
                        protocol = ChatService.ProtocolVersion,
                        name = "Fake host",
                        proof = "not-the-right-proof",
                    });
                }
                catch
                {
                    // The guest can close the socket as soon as it rejects us.
                }
            });

            using var fakeGuest = new ChatService();
            fakeGuest.Join("Fake guest", "127.0.0.1", fakePort, "some-passcode");
            ChatStateDto fakeState = WaitFor(
                fakeGuest, state => !state.Active && state.Error != null, "unverified host");
            Check("a host with the wrong proof is rejected",
                fakeState.Error?.Contains("verified", StringComparison.OrdinalIgnoreCase) == true);
            fakeListener.Stop();
            fakeHost.Wait(TimeSpan.FromSeconds(5));

            using var plainListener = new TcpListener(IPAddress.Loopback, 0);
            plainListener.Start();
            int plainPort = ((IPEndPoint)plainListener.LocalEndpoint).Port;
            Task plainHost = Task.Run(async () =>
            {
                try
                {
                    using TcpClient client = await plainListener.AcceptTcpClientAsync();
                    using NetworkStream stream = client.GetStream();
                    await WriteTestFrameAsync(stream, new
                    {
                        type = "challenge",
                        protocol = ChatService.ProtocolVersion,
                        nonce = "plain-nonce",
                    });
                    using JsonDocument hello = await ReadTestFrameAsync(stream);
                    await WriteTestFrameAsync(stream, new
                    {
                        type = "welcome",
                        protocol = ChatService.ProtocolVersion,
                        name = "Plain host",
                        proof = ChatPasscode.HostProof("plain-nonce", passcode),
                    });
                    await WriteTestFrameAsync(stream, new
                    {
                        type = "message",
                        id = "plain-1",
                        text = "plaintext should not arrive",
                        sentAt = "2026-12-02T00:00:00Z",
                    });
                }
                catch
                {
                    // The guest rejects the plaintext frame and closes.
                }
            });

            using var plainGuest = new ChatService();
            plainGuest.Join("Plain guest", "127.0.0.1", plainPort, passcode);
            ChatStateDto plainState = WaitFor(
                plainGuest, state => !state.Active && state.Error != null, "plaintext rejection");
            Check("a plaintext frame after the handshake is rejected",
                plainState.Error?.Contains("authentication", StringComparison.OrdinalIgnoreCase) == true);
            Check("the plaintext frame is not delivered",
                plainState.Messages.All(message => message.Text != "plaintext should not arrive"));
            plainListener.Stop();
            plainHost.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            checks.Add("FAIL chat exception: " + ex.Message);
            pass = false;
        }

        return $"chat loopback: {string.Join(", ", checks)} -> {(pass ? "PASS" : "FAIL")}";
    }

    private static ChatStateDto WaitFor(
        ChatService service, Func<ChatStateDto, bool> condition, string label)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            ChatStateDto state = service.Snapshot();
            if (condition(state))
            {
                return state;
            }

            Thread.Sleep(20);
        }

        throw new TimeoutException("Timed out waiting for " + label + ".");
    }

    private static async Task WriteTestFrameAsync(NetworkStream stream, object frame)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(frame, TestJson);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header);
        await stream.WriteAsync(payload);
        await stream.FlushAsync();
    }

    private static async Task<JsonDocument> ReadTestFrameAsync(NetworkStream stream)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > 64 * 1024)
        {
            throw new InvalidDataException("Invalid test frame length.");
        }

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload);
        return JsonDocument.Parse(payload);
    }
}
