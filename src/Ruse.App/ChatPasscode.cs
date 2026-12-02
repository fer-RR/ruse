using System.Security.Cryptography;
using System.Text;

namespace Ruse.App;

/// <summary>
/// Passcode policy and the challenge-response proof used by the LAN text chat.
/// The passcode never crosses the wire: both sides derive a proof from the
/// passcode and a per-connection nonce.
/// </summary>
internal static class ChatPasscode
{
    public const int MinLength = 4;
    public const int MaxLength = 64;
    private const int Iterations = 150_000;
    private const int GeneratedLength = 8;
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string Create()
    {
        Span<byte> bytes = stackalloc byte[GeneratedLength];
        Span<char> code = stackalloc char[GeneratedLength];
        RandomNumberGenerator.Fill(bytes);
        for (int i = 0; i < code.Length; i++)
        {
            code[i] = Alphabet[bytes[i] % Alphabet.Length];
        }

        return new string(code);
    }

    public static string ClientProof(string nonce, string passcode) =>
        Proof(nonce, passcode, "client");

    public static string HostProof(string nonce, string passcode) =>
        Proof(nonce, passcode, "host");

    public static bool Matches(string expected, string actual)
    {
        if (string.IsNullOrEmpty(actual))
        {
            return false;
        }

        byte[] left = Encoding.UTF8.GetBytes(expected);
        byte[] right = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static string Proof(string nonce, string passcode, string role)
    {
        // The nonce is unique per connection, so a captured proof is useless
        // on the next connection. PBKDF2 also slows offline guesses against a
        // short passcode if a handshake is recorded.
        byte[] salt = Encoding.UTF8.GetBytes($"ruse-chat-v3:{role}:{nonce}");
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
            passcode, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return Convert.ToBase64String(hash);
    }
}
