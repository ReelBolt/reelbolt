using System.Security.Cryptography;
using System.Text;

namespace ReelBolt.Engine.Host.Local;

internal sealed class UiCredential
{
    public const string CookieName = "reelbolt_engine_token";
    private const string Purpose = "ui-cookie";

    private readonly byte[] _expected;

    public UiCredential(string engineToken)
    {
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(engineToken), Encoding.UTF8.GetBytes(Purpose));
        Value = Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _expected = Encoding.UTF8.GetBytes(Value);
    }

    public string Value { get; }

    public bool Matches(string? presented) =>
        presented is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), _expected);
}
