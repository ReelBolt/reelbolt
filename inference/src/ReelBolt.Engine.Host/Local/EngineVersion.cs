namespace ReelBolt.Engine.Host.Local;

/// <summary>The engine version that <c>version</c> prints and the identity header carries.</summary>
public static class EngineVersion
{
    public const string HeaderName = "X-ReelBolt-Engine";
    public const string ChallengeHeaderName = "X-ReelBolt-Challenge";
    public const int MinChallengeLength = 22;
    public const int MaxChallengeLength = 128;
    public const string VersionHeaderName = "X-ReelBolt-Engine-Version";

    public const string UnstampedVersion = "0.0.0-dev";

    public static string Current { get; } = Normalize(
        typeof(EngineVersion).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion);

    public static string Normalize(string? informationalVersion)
    {
        var version = informationalVersion?.Split('+', 2)[0].Trim();
        return string.IsNullOrEmpty(version) ? UnstampedVersion : version;
    }

    public static string? Respond(string token, Microsoft.Extensions.Primitives.StringValues challenge)
    {
        if (challenge.Count != 1 || challenge[0] is not { Length: >= MinChallengeLength and <= MaxChallengeLength } nonce || !nonce.All(IsNonceChar))
        {
            return null;
        }

        var key = System.Text.Encoding.UTF8.GetBytes(token);
        return Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(key, System.Text.Encoding.UTF8.GetBytes(nonce)));
    }

    private static bool IsNonceChar(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-';
}
