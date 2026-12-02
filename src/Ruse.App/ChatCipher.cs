using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Ruse.App;

/// <summary>
/// Per-link chat encryption. Both peers derive direction-specific AES-GCM
/// keys from the verified passcode proofs and the connection nonce. TCP keeps
/// frames ordered, so a 96-bit counter is enough for the nonce and never
/// repeats within a session.
/// </summary>
internal sealed class ChatCipher : IDisposable
{
    public const int TagBytes = 16;
    private const int NonceBytes = 12;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("ruse-chat-v4");

    private readonly AesGcm _send;
    private readonly AesGcm _receive;
    private ulong _sendCounter = 1;
    private ulong _receiveCounter = 1;

    private ChatCipher(byte[] sendKey, byte[] receiveKey)
    {
        _send = new AesGcm(sendKey, TagBytes);
        _receive = new AesGcm(receiveKey, TagBytes);
    }

    public static ChatCipher Create(
        string clientProof, string hostProof, string nonce, bool host)
    {
        byte[] input = Encoding.UTF8.GetBytes(clientProof + ":" + hostProof);
        byte[] salt = Encoding.UTF8.GetBytes(nonce);
        byte[] clientToHost = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, input, 32, salt,
            Encoding.UTF8.GetBytes("ruse-chat-v4/c2h"));
        byte[] hostToClient = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, input, 32, salt,
            Encoding.UTF8.GetBytes("ruse-chat-v4/h2c"));

        try
        {
            return host
                ? new ChatCipher(hostToClient, clientToHost)
                : new ChatCipher(clientToHost, hostToClient);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(clientToHost);
            CryptographicOperations.ZeroMemory(hostToClient);
        }
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        var payload = new byte[plaintext.Length + TagBytes];
        Span<byte> nonce = stackalloc byte[NonceBytes];
        WriteNonce(nonce, _sendCounter++);
        _send.Encrypt(
            nonce,
            plaintext,
            payload.AsSpan(0, plaintext.Length),
            payload.AsSpan(plaintext.Length, TagBytes),
            AssociatedData);
        return payload;
    }

    public byte[] Decrypt(ReadOnlySpan<byte> payload)
    {
        if (payload.Length <= TagBytes)
        {
            throw new CryptographicException("The encrypted chat frame is too short.");
        }

        int length = payload.Length - TagBytes;
        var plaintext = new byte[length];
        Span<byte> nonce = stackalloc byte[NonceBytes];
        WriteNonce(nonce, _receiveCounter);
        _receive.Decrypt(
            nonce,
            payload[..length],
            payload[length..],
            plaintext,
            AssociatedData);
        _receiveCounter++;
        return plaintext;
    }

    public void Dispose()
    {
        _send.Dispose();
        _receive.Dispose();
    }

    private static void WriteNonce(Span<byte> nonce, ulong counter)
    {
        nonce.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }
}
