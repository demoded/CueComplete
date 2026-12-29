using System.Text;
using CueComplete.Core;
using Xunit;

namespace CueComplete.Tests;

public class CueFileWriterEncodingTests
{
    public CueFileWriterEncodingTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void Save_WithWindows1252OriginalEncodingAndFrenchText_WritesUtf8WithBom()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"cue_utf8_{Guid.NewGuid():N}.cue");
        try
        {
            var win1252 = Encoding.GetEncoding(1252);
            var cueData = new CueData
            {
                Artist = "Mylène Farmer",
                Album = "Live À Bercy",
                OriginalEncoding = win1252,
                OriginalLines = new List<string>
                {
                    "PERFORMER \"Mylene Farmer\"",
                    "TITLE \"Live à Bercy\"",
                    "FILE \"test.flac\" WAVE",
                    "  TRACK 01 AUDIO",
                    "    INDEX 01 00:00:00"
                }
            };

            CueFileWriter.Save(tempFile, cueData);

            var bytes = File.ReadAllBytes(tempFile);
            Assert.True(bytes.Length >= 3);
            Assert.Equal(0xEF, bytes[0]);
            Assert.Equal(0xBB, bytes[1]);
            Assert.Equal(0xBF, bytes[2]);

            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var decoded = strictUtf8.GetString(bytes, 3, bytes.Length - 3);
            Assert.Contains("PERFORMER \"Mylène Farmer\"", decoded);
            Assert.Contains("TITLE \"Live À Bercy\"", decoded);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
        }
    }

    [Fact]
    public void Save_WithNonUtf8OriginalEncodingAndAsciiOnly_WritesUtf8WithBom()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"cue_utf8_ascii_{Guid.NewGuid():N}.cue");
        try
        {
            var cueData = new CueData
            {
                Artist = "Test Artist",
                Album = "Test Album",
                OriginalEncoding = Encoding.GetEncoding(1251),
                OriginalLines = new List<string>
                {
                    "FILE \"test.flac\" WAVE",
                    "  TRACK 01 AUDIO",
                    "    INDEX 01 00:00:00"
                }
            };

            CueFileWriter.Save(tempFile, cueData);

            var bytes = File.ReadAllBytes(tempFile);
            Assert.True(bytes.Length >= 3);
            Assert.Equal(0xEF, bytes[0]);
            Assert.Equal(0xBB, bytes[1]);
            Assert.Equal(0xBF, bytes[2]);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
        }
    }

    [Fact]
    public void Save_RoundTripFromWin1252File_ConvertsOutputToUtf8AndPreservesBackup()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"cue_roundtrip_{Guid.NewGuid():N}.cue");
        try
        {
            var win1252 = Encoding.GetEncoding(1252);
            var originalContent = string.Join("\r\n", new[]
            {
                "PERFORMER \"Mylene Farmer\"",
                "TITLE \"Live à Bercy (CD1)\"",
                "REM CATALOGNUMBER \"537 064-2\"",
                "FILE \"Mylene Farmer - Live à Bercy (CD1).flac\" WAVE",
                "  TRACK 01 AUDIO",
                "    INDEX 01 00:00:00"
            });
            var originalBytes = win1252.GetBytes(originalContent);
            File.WriteAllBytes(tempFile, originalBytes);

            var parsed = CueFileParser.Parse(tempFile);
            parsed.Artist = "Mylène Farmer";
            parsed.Album = "Live À Bercy";

            CueFileWriter.Save(tempFile, parsed);

            // Backup preserves exact original Win-1252 bytes
            var backupBytes = File.ReadAllBytes(tempFile + ".bak");
            Assert.Equal(originalBytes, backupBytes);

            // Saved cue file is UTF-8 with BOM
            var savedBytes = File.ReadAllBytes(tempFile);
            Assert.True(savedBytes.Length >= 3);
            Assert.Equal(0xEF, savedBytes[0]);
            Assert.Equal(0xBB, savedBytes[1]);
            Assert.Equal(0xBF, savedBytes[2]);

            // Re-parsing reads back exact UTF-8 characters and detects UTF-8
            var reparsed = CueFileParser.Parse(tempFile);
            Assert.Equal(Encoding.UTF8.CodePage, reparsed.OriginalEncoding.CodePage);
            Assert.Equal("Mylène Farmer", reparsed.Artist);
            Assert.Equal("Live À Bercy", reparsed.Album);
            Assert.Contains(reparsed.OriginalLines, l => l == "FILE \"Mylene Farmer - Live à Bercy (CD1).flac\" WAVE");
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (File.Exists(tempFile + ".bak")) File.Delete(tempFile + ".bak");
        }
    }
}
