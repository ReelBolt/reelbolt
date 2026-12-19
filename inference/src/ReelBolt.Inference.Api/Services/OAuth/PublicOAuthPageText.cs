namespace ReelBolt.Inference.Api.Services.OAuth;

public sealed record PublicOAuthPageText(
    string HtmlLang,
    string ConsentTitle,
    string ConsentSignedIn,
    string ConsentAsking,
    string Approve,
    string Deny,
    string DeviceTitle,
    string DeviceCodeIntro,
    string DeviceCodeLabel,
    string Continue,
    string InvalidCode,
    string SignInRequest,
    string RequestedAt,
    string PermissionsIntro,
    string OnlyApprove,
    string CodeLabel,
    string CodeMatches,
    string ConfirmMatch,
    string Approved,
    string Denied,
    string RoleRefused,
    string ErrorTitle,
    string ErrorBody)
{
    public const string CookieName = "rb_locale";

    public static readonly PublicOAuthPageText English = new(
        "en",
        "Authorize ReelBolt CLI",
        "You are signed in. Approving sends a single-use code to the CLI.",
        "ReelBolt CLI is asking for access to your workspace with these scopes:",
        "Approve",
        "Deny",
        "Connect a device",
        "The code is shown by the command that is waiting to sign in.",
        "Code shown in your terminal",
        "Continue",
        "That code is not valid, or it has expired. Check the code and try again.",
        "is asking to sign in to your workspace.",
        "Requested at",
        "It asks for these permissions:",
        "Only approve a code you started yourself.",
        "Code:",
        "This code matches the one shown in my terminal",
        "Confirm that the code matches the one in your terminal before approving.",
        "Approved. You can return to your terminal.",
        "Denied. You can return to your terminal.",
        "Your role cannot grant this access. Ask an organization owner or admin to approve this code.",
        "Authorization failed",
        "This request cannot be authorized.")
    {
        DenyHint = "If you did not just run a sign-in command, deny this request."
    };

    public static readonly PublicOAuthPageText Italian = new(
        "it",
        "Autorizza la CLI di ReelBolt",
        "Hai effettuato l'accesso. Approvando, alla CLI viene inviato un codice monouso.",
        "La CLI di ReelBolt chiede l'accesso al tuo spazio di lavoro con questi ambiti:",
        "Approva",
        "Nega",
        "Collega un dispositivo",
        "Il codice è mostrato dal comando che è in attesa di accedere.",
        "Codice mostrato nel terminale",
        "Continua",
        "Il codice non è valido oppure è scaduto. Controlla il codice e riprova.",
        "chiede di accedere al tuo spazio di lavoro.",
        "Richiesta il",
        "Chiede questi permessi:",
        "Approva solo un codice che hai avviato tu.",
        "Codice:",
        "Questo codice corrisponde a quello mostrato nel mio terminale",
        "Conferma che il codice corrisponda a quello nel tuo terminale prima di approvare.",
        "Approvato. Puoi tornare al terminale.",
        "Negato. Puoi tornare al terminale.",
        "Il tuo ruolo non può concedere questo accesso. Chiedi a un proprietario o amministratore dell'organizzazione di approvare questo codice.",
        "Autorizzazione non riuscita",
        "Questa richiesta non può essere autorizzata.")
    {
        DenyHint = "Se non hai appena eseguito un comando di accesso, nega questa richiesta."
    };

    public string DenyHint { get; init; } = string.Empty;

    public static PublicOAuthPageText For(string? locale) =>
        string.Equals(locale, Italian.HtmlLang, StringComparison.Ordinal) ? Italian : English;

    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 35) return null;
        string primary = value.Trim().Split('-', '_')[0].ToLowerInvariant();
        return primary is "en" or "it" ? primary : null;
    }

    public static string? FromAcceptLanguage(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var ranked = new List<(string Tag, double Weight, int Order)>();
        int order = 0;
        foreach (string part in header.Split(','))
        {
            string[] pieces = part.Split(';');
            double weight = 1;
            foreach (string param in pieces.Skip(1))
            {
                string p = param.Trim();
                if (p.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(p[2..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double q))
                    weight = q;
            }
            ranked.Add((pieces[0].Trim(), weight, order++));
        }
        foreach (var entry in ranked.OrderByDescending(r => r.Weight).ThenBy(r => r.Order))
        {
            if (entry.Weight <= 0) continue;
            if (Normalize(entry.Tag) is { } match) return match;
        }
        return null;
    }
}
