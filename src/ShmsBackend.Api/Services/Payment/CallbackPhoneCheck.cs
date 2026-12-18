namespace ShmsBackend.Api.Services.Payment;

/// <summary>
/// F5 (M-Pesa fraud review): compares the phone a success callback names with the phone we sent the prompt to. Safaricom
/// sends our prompt to our number, so a different number is a sign the callback was not what it claims: it is recorded as a
/// security event (the payment itself is still settled from our own stored amount). Safaricom may mask the number
/// (for example 2547******84); masked digits are skipped and only the visible ones compared.
/// </summary>
public static class CallbackPhoneCheck
{
    /// <summary>true = same number, false = a different number, null = cannot tell (missing on either side).</summary>
    public static bool? Matches(string? prompted, string? fromCallback)
    {
        var p = Normalize(prompted);
        if (p == null || string.IsNullOrWhiteSpace(fromCallback)) return null;

        var c = new string(fromCallback.Where(ch => char.IsDigit(ch) || ch == '*').ToArray());
        if (c.Length == 0) return null;
        if (!c.Contains('*')) return Normalize(c) == p;

        // masked: put it in the same 254… form, then compare only the digits that are shown
        if (c.StartsWith("0")) c = "254" + c[1..];
        if (c.Length != p.Length) return null;
        var shown = 0;
        for (var i = 0; i < c.Length; i++)
        {
            if (c[i] == '*') continue;
            if (c[i] != p[i]) return false;
            shown++;
        }
        return shown >= 6 ? true : null; // too few digits shown to say
    }

    /// <summary>07XXXXXXXX, 7XXXXXXXX, +2547XXXXXXXX → 2547XXXXXXXX. Null when there are no digits.</summary>
    public static string? Normalize(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return null;
        var d = new string(phone.Where(char.IsDigit).ToArray());
        if (d.Length == 0) return null;
        if (d.StartsWith("0")) return "254" + d[1..];
        if (d.Length == 9 && (d[0] == '7' || d[0] == '1')) return "254" + d;
        return d;
    }

    /// <summary>For messages: 2547****084.</summary>
    public static string Mask(string? phone)
    {
        var d = Normalize(phone) ?? (phone ?? "");
        return d.Length >= 7 ? d[..4] + "****" + d[^3..] : "****";
    }
}
