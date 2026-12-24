namespace ShmsBackend.Api.Helpers;

/// <summary>
/// Checks that an uploaded file really is the type its name says, by reading its first bytes.
/// A renamed file (for example a program named "id.jpg") is refused.
/// </summary>
public static class FileSignature
{
    private static readonly byte[] Pdf = { 0x25, 0x50, 0x44, 0x46, 0x2D };          // %PDF-
    private static readonly byte[] Jpg = { 0xFF, 0xD8, 0xFF };
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] Gif = { 0x47, 0x49, 0x46, 0x38 };               // GIF8
    private static readonly byte[] Riff = { 0x52, 0x49, 0x46, 0x46 };              // RIFF....WEBP
    private static readonly byte[] Webp = { 0x57, 0x45, 0x42, 0x50 };
    private static readonly byte[] Ole = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }; // .doc / .xls
    private static readonly byte[] Zip = { 0x50, 0x4B, 0x03, 0x04 };              // .docx / .xlsx

    /// <summary>True when the first bytes of the file match its extension.</summary>
    public static bool Matches(IFormFile file)
    {
        var head = new byte[512];
        int read;
        using (var s = file.OpenReadStream())
            read = ReadUpTo(s, head);
        return Matches(Path.GetExtension(file.FileName), head.AsSpan(0, read));
    }

    public static bool Matches(string extension, ReadOnlySpan<byte> head)
    {
        switch (extension.ToLowerInvariant())
        {
            case ".pdf": return head.StartsWith(Pdf);
            case ".jpg":
            case ".jpeg": return head.StartsWith(Jpg);
            case ".png": return head.StartsWith(Png);
            case ".gif": return head.StartsWith(Gif);
            case ".webp": return head.Length >= 12 && head.StartsWith(Riff) && head.Slice(8, 4).SequenceEqual(Webp);
            case ".doc":
            case ".xls": return head.StartsWith(Ole);
            case ".docx":
            case ".xlsx": return head.StartsWith(Zip);
            case ".txt": return head.Length > 0 && head.IndexOf((byte)0) < 0; // plain text has no zero bytes
            default: return false;
        }
    }

    private static int ReadUpTo(Stream s, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = s.Read(buffer, total, buffer.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}
