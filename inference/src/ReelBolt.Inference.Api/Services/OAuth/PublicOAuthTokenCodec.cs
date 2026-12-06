using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace ReelBolt.Inference.Api.Services.OAuth;

/// <summary>
/// The public CLI's OAuth credentials: opaque tokens, their SHA-256 hashes, the PKCE S256 check and the
/// device user code. The plaintext is returned to the client once; only a hash is stored.
/// </summary>
public static class PublicOAuthTokenCodec
{
    public const string ClientId = "reelbolt-cli";
    public const string Prefix = "rbo_";
    public const string AccessPrefix = "rbo_at_";
    public const string RefreshPrefix = "rbo_rt_";
    public const string DevicePrefix = "rbo_dc_";

    public const int SecretBytes = 32;
    public const int MinVerifierLength = 43;
    public const int MaxVerifierLength = 128;
    private const string UserCodeAlphabet = "BCDFGHJKLMNPQRSTVWXZ";
    private const int UserCodeLength = 8;

    public static string Generate(string prefix) =>
        prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SecretBytes));

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool IsOAuthToken(string? token) =>
        token is not null && token.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool IsAccessToken(string? token) =>
        token is not null && token.StartsWith(AccessPrefix, StringComparison.Ordinal);

    public static bool FixedTimeEquals(string left, string right)
    {
        byte[] a = Encoding.UTF8.GetBytes(left);
        byte[] b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static bool IsBase64Url(string value, int minLength, int maxLength)
    {
        if (value.Length < minLength || value.Length > maxLength) return false;
        foreach (char c in value)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
        return true;
    }

    public static bool VerifyPkce(string verifier, string challenge) =>
        IsVerifier(verifier) && FixedTimeEquals(ChallengeFor(verifier), challenge);

    public static bool IsVerifier(string value)
    {
        if (value.Length < MinVerifierLength || value.Length > MaxVerifierLength) return false;
        foreach (char c in value)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~')) return false;
        return true;
    }

    public static string ChallengeFor(string verifier) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

    public static string NewUserCode()
    {
        char[] code = new char[UserCodeLength];
        for (int i = 0; i < UserCodeLength; i++)
            code[i] = UserCodeAlphabet[RandomNumberGenerator.GetInt32(UserCodeAlphabet.Length)];
        return $"{new string(code, 0, 4)}-{new string(code, 4, 4)}";
    }

    public static string NormalizeUserCode(string? userCode)
    {
        if (string.IsNullOrWhiteSpace(userCode)) return string.Empty;
        StringBuilder normalized = new(UserCodeLength);
        foreach (char c in userCode)
        {
            if (c is '-' or ' ') continue;
            normalized.Append(char.ToUpperInvariant(c));
        }
        return normalized.ToString();
    }

    public static string HashUserCode(string? userCode) => Hash(NormalizeUserCode(userCode));
}
