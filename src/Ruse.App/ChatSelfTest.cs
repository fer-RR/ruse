namespace Ruse.App;

/// <summary>Loopback-only chat check for --chat-test; no network or UI needed.</summary>
internal static class ChatSelfTest
{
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
}
