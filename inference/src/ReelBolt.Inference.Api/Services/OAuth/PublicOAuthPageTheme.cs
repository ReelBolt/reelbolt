using System.Security.Cryptography;
using System.Text;

namespace ReelBolt.Inference.Api.Services.OAuth;

/// <summary>
/// The self-contained look of the browser-facing OAuth pages and the Content-Security-Policy that admits it.
/// </summary>
public static class PublicOAuthPageTheme
{
    /// <summary>The exact text served between the style tags, and the input of the style-src hash.</summary>
    public static readonly string Style = """
        :root{color-scheme:light dark;--body:#faf9fc;--surface:#fff;--border:#d6d2e1;--control:#6f6a7d;--text:#1b1824;--dim:#625d70;--raised:#f1eff6;--focus:#6d28d9;--square:#ebe3fe;--mark:#2e1065}
        @media (prefers-color-scheme: dark){:root{--body:#0b0b12;--surface:#15131d;--border:#2e2a3a;--control:#8c849a;--text:#f5f3f8;--dim:#a79fb4;--raised:#1d1927;--focus:#c4b5fd;--square:#2e1065;--mark:#dccdfc}}
        *{box-sizing:border-box}
        body{margin:0;min-height:100vh;min-height:100dvh;display:flex;align-items:center;justify-content:center;padding:16px;background:var(--body);color:var(--text);font:16px/1.5 Inter,system-ui,-apple-system,"Segoe UI",Roboto,sans-serif}
        main{width:100%;max-width:420px;min-width:0;padding:24px;background:var(--surface);border:1px solid var(--border);border-radius:8px;overflow-wrap:anywhere}
        @media (min-width:480px){main{padding:32px}}
        .mark{display:block;margin:0 auto 12px}
        .mark rect{fill:var(--square)}
        .mark .r{stroke:var(--mark)}
        .mark .bolt{fill:#6d28d9;stroke:var(--square)}
        h1,h2{text-align:center;line-height:1.3}
        h1{margin:0;font-size:26px}
        h2{margin:4px 0 20px;font-size:16px;font-weight:500;color:var(--dim)}
        p{margin:0 0 16px}
        .notice{padding:10px 12px;background:var(--raised);border:1px solid var(--border);border-left:3px solid var(--focus);border-radius:4px}
        ul{margin:0 0 20px;padding:8px 12px 8px 32px;background:var(--raised);border:1px solid var(--border);border-radius:4px}
        li{padding:3px 0}
        code{font-family:"JetBrains Mono",ui-monospace,SFMono-Regular,Menlo,monospace;font-size:.9em;overflow-wrap:anywhere}
        label{display:block;min-height:44px}
        label:has(input[type=checkbox]){display:flex;align-items:center;gap:12px;cursor:pointer}
        input:not([type=checkbox]){display:block;width:100%;min-height:44px;margin-top:6px;padding:8px 12px;background:var(--surface);color:inherit;border:1px solid var(--control);border-radius:4px;font:inherit}
        input[type=checkbox]{width:24px;height:24px;flex:none;margin:0;accent-color:#6d28d9}
        button{display:block;width:100%;min-height:44px;padding:10px 16px;background:#6d28d9;color:#fff;border:1px solid #6d28d9;border-radius:4px;font:inherit;font-weight:600;cursor:pointer}
        button:hover{background:#5b21b6;border-color:#5b21b6}
        button.quiet{margin-top:10px;background:transparent;color:inherit;border-color:var(--control)}
        button.quiet:hover{background:var(--raised);border-color:var(--control)}
        :is(button,input):focus-visible{outline:2px solid var(--focus);outline-offset:2px}
        """.ReplaceLineEndings("\n");

    private static readonly string StyleHash =
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Style)));

    /// <summary>The brand mark as inline SVG, with the geometry of the dashboard's BrandMark.</summary>
    public const string BrandMark =
        """<svg class="mark" width="56" height="56" viewBox="0 0 120 120" fill="none" aria-hidden="true" focusable="false"><rect width="120" height="120" rx="28"/><path class="r" d="M36 96V24H62a21 21 0 0 1 0 42H36" fill="none" stroke-width="14" stroke-linejoin="round"/><path class="bolt" d="M68 12 L28 68 H54 L46 108 L92 48 H64 Z" stroke-width="5" stroke-linejoin="round" paint-order="stroke" transform="translate(66 80) scale(-.68 .68) translate(-60 -60)"/></svg>""";

    /// <summary>A form-action value for a page that has no form.</summary>
    public const string NoForms = "'none'";

    /// <summary>A form-action value for a page whose form and its redirects stay on this origin.</summary>
    public const string SameOriginForms = "'self'";

    /// <summary>A form-action value that also admits the redirect to one already validated loopback redirect_uri.</summary>
    public static string LoopbackForms(string validatedRedirectUri)
    {
        Uri uri = new(validatedRedirectUri);
        string host = uri.HostNameType == UriHostNameType.IPv6 ? "*" : uri.Host;
        return $"{SameOriginForms} {uri.Scheme}://{host}:{uri.Port}";
    }

    /// <summary>The enforced policy for one page.</summary>
    public static string ContentSecurityPolicy(string formAction) =>
        $"default-src 'none'; style-src 'sha256-{StyleHash}'; base-uri 'none'; frame-ancestors 'none'; form-action {formAction}";
}
