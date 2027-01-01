namespace ShmsBackend.Api.Common;

/// <summary>Masks personal data before it is written to a log, so logs can be shared or kept without exposing people.</summary>
public static class LogMask
{
    /// <summary>ronald@example.com becomes r*****@example.com.</summary>
    public static string Email(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "(none)";
        var at = email.IndexOf('@');
        if (at <= 0) return "***";
        return email[0] + "*****" + email[at..];
    }

    private static readonly System.Text.RegularExpressions.Regex EmailPattern =
        new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", System.Text.RegularExpressions.RegexOptions.Compiled);
    // Kenyan mobile numbers: 07xxxxxxxx, 01xxxxxxxx, 2547xxxxxxxx, 2541xxxxxxxx, +254...
    private static readonly System.Text.RegularExpressions.Regex PhonePattern =
        new(@"(?<!\d)(?:\+?254|0)[17]\d{8}(?!\d)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Safety net for text that is kept (the log files): masks every email address and Kenyan phone
    /// number in it, including ones inside error text from other services (e.g. the email provider's reply).</summary>
    public static string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var t = EmailPattern.Replace(text, m => Email(m.Value));
        return PhonePattern.Replace(t, m => Phone(m.Value));
    }

    /// <summary>0712345678 becomes 07******78.</summary>
    public static string Phone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return "(none)";
        var p = phone.Trim();
        return p.Length <= 4 ? "****" : p[..2] + new string('*', p.Length - 4) + p[^2..];
    }
}
