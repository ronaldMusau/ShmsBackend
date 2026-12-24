using System.Linq;
using System.Text;
using FluentAssertions;
using ShmsBackend.Api.Helpers;
using Xunit;

namespace ShmsBackend.Tests;

public class FileSignatureTests
{
    private static byte[] B(params int[] b) => b.Select(x => (byte)x).ToArray();

    [Fact]
    public void Real_files_pass()
    {
        FileSignature.Matches(".pdf", Encoding.ASCII.GetBytes("%PDF-1.7 ...")).Should().BeTrue();
        FileSignature.Matches(".JPG", B(0xFF, 0xD8, 0xFF, 0xE0, 0, 0)).Should().BeTrue();
        FileSignature.Matches(".png", B(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0)).Should().BeTrue();
        FileSignature.Matches(".webp", Encoding.ASCII.GetBytes("RIFF\0\0\0\0WEBPVP8 ")).Should().BeTrue();
        FileSignature.Matches(".docx", B(0x50, 0x4B, 0x03, 0x04, 0x14)).Should().BeTrue();
        FileSignature.Matches(".txt", Encoding.UTF8.GetBytes("Leaking tap in the kitchen")).Should().BeTrue();
    }

    [Fact]
    public void Renamed_files_are_refused()
    {
        var exe = B(0x4D, 0x5A, 0x90, 0x00, 0x03);                     // a Windows program
        FileSignature.Matches(".jpg", exe).Should().BeFalse();
        FileSignature.Matches(".pdf", exe).Should().BeFalse();
        FileSignature.Matches(".txt", exe).Should().BeFalse();        // zero byte inside
        FileSignature.Matches(".png", B(0xFF, 0xD8, 0xFF)).Should().BeFalse(); // a JPG named .png
        FileSignature.Matches(".webp", Encoding.ASCII.GetBytes("RIFF\0\0\0\0WAVEfmt ")).Should().BeFalse();
        FileSignature.Matches(".pdf", System.Array.Empty<byte>()).Should().BeFalse();
        FileSignature.Matches(".svg", Encoding.ASCII.GetBytes("<svg>")).Should().BeFalse();
    }
}
