using System.Text.RegularExpressions;

namespace GisAPI.Diagnostics;

/// <summary>
/// Nettoie tout texte avant de le garder en base : un message d'erreur peut contenir un mot de passe
/// de connexion, un jeton ou l'e-mail d'un client.
/// </summary>
public static partial class ErrorSanitizer
{
    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|mot_?de_?passe|secret|token|access_token|refresh_token|api[-_]?key|authorization)\b(""?\s*[:=]\s*""?)(?:Bearer\s+)?[^\s;,&""'}]+")]
    private static partial Regex SecretPair();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)?|\bcly[k]?_[A-Za-z0-9_-]+|\bgsk_[A-Za-z0-9]+")]
    private static partial Regex RawToken();

    [GeneratedRegex(@"([A-Za-z0-9])[A-Za-z0-9._%+-]*@([A-Za-z0-9.-]+\.[A-Za-z]{2,})")]
    private static partial Regex Email();

    // Identifiant de session du boîtier/hash, nombres, guid : variables d'une occurrence à l'autre.
    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}|\b[0-9a-fA-F]{12,}\b|\d+")]
    private static partial Regex Variable();

    [GeneratedRegex(@"\?[^\s'"")]*")]
    private static partial Regex QueryString();

    public static string? Clean(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return text;
        // Borné AVANT les expressions régulières : un corps de plusieurs Mo ne doit rien coûter.
        if (text.Length > max * 2) text = text[..(max * 2)];
        // \0 est refusé par le type jsonb de PostgreSQL.
        text = text.Replace("\0", "");
        text = SecretPair().Replace(text, "$1$2***");
        text = Bearer().Replace(text, "Bearer ***");
        text = RawToken().Replace(text, "***");
        text = Email().Replace(text, "$1***@$2");
        return text.Length > max ? text[..max] : text;
    }

    /// <summary>Forme stable d'un message, pour reconnaître le même problème d'une fois sur l'autre.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length > 300) text = text[..300];
        return Variable().Replace(QueryString().Replace(text, ""), "#").Trim().ToLowerInvariant();
    }

    /// <summary>Adresse d'écran sans domaine ni paramètres (un lien de réinitialisation y met son jeton).</summary>
    public static string? PagePath(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme.StartsWith("http") ? uri.AbsolutePath : url;
        return Clean(path.Split('?', '#')[0], 300);
    }
}
