namespace ReelBolt.Shared.Data.Models;

/// <summary>The words the customer sees for the spoken-line files of a film (their folder and their names), in the language the run's initiator saved; English when none or another is saved. The one place these strings live.</summary>
public static class VoiceLineLabels
{
    /// <summary>True for an Italian locale tag (<c>it</c>, <c>it-IT</c>).</summary>
    public static bool IsItalian(string? locale) =>
        !string.IsNullOrWhiteSpace(locale) && (locale.Trim().Equals("it", StringComparison.OrdinalIgnoreCase) || locale.Trim().StartsWith("it-", StringComparison.OrdinalIgnoreCase));

    /// <summary>The project folder the lines are shown in.</summary>
    public static string Folder(string? locale) => IsItalian(locale) ? "Voci narranti" : "Voiceovers";

    /// <summary>The name of line number <paramref name="number"/> (1 based), with its extension; a pickup (a re-recorded line) has its own name.</summary>
    public static string FileName(string? locale, int number, bool pickup = false) =>
        (IsItalian(locale) ? (pickup ? "Correzione " : "Voce narrante ") : (pickup ? "Pickup " : "Voiceover ")) + number + ".wav";
}
