// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Cryptography;
using System.Text;
using MegaGlass.Features.Account;
using MegaGlass.Features.Contacts;
using Xunit;

namespace MegaGlass.Tests;

/// The QR encoder against codes from Nayuki's qrcodegen 1.8.0 (byte mode, level M, no boost of
/// the error correction level). python-qrcode 7.4.2 makes the same modules with each mask,
/// zxing-cpp makes the same codes for the byte-mode texts, and every code decodes with zxing-cpp.
public class QrCodeTests
{
    private static string Hash(QrCode code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(code.ToString())));

    private static readonly string Alphabet213 = string.Concat(Enumerable.Range(0, 213).Select(i => (char)('A' + i % 26)));

    [Fact]
    public void HelloWorldMatchesTheReferenceModuleForModule()
    {
        var code = QrCode.Encode("HELLO WORLD");
        Assert.NotNull(code);
        Assert.Equal(1, code.Version);
        Assert.Equal(21, code.Size);
        Assert.Equal(4, code.Mask);
        Assert.Equal("""
            111111101100101111111
            100000100001001000001
            101110100101001011101
            101110101001001011101
            101110101110101011101
            100000101001001000001
            111111101010101111111
            000000001001100000000
            100010111111011111001
            000100001011100001111
            001111110011011010010
            111110001100010000000
            111110101010101100110
            000000001010111101011
            111111101110101011010
            100000100101110110011
            101110101101011000110
            101110100100100011011
            101110100111000111000
            100000100001010000000
            111111101111111110101

            """.ReplaceLineEndings("\n"), code.ToString());
    }

    [Fact]
    public void ShortLinkMatchesTheReferenceModuleForModule()
    {
        var code = QrCode.Encode("https://mega.io");
        Assert.NotNull(code);
        Assert.Equal(2, code.Version);
        Assert.Equal(0, code.Mask);
        Assert.Equal("""
            1111111001000100101111111
            1000001011111011101000001
            1011101001001110101011101
            1011101001101111001011101
            1011101011010010001011101
            1000001000000100001000001
            1111111010101010101111111
            0000000000011110100000000
            1010101000111011100010010
            1010000000111011011000001
            1101111001011100011110111
            0100000010110000100010010
            0111011011101001111001011
            0010100001011100111001001
            1010001001111010011100111
            0100110101001111001010010
            1011001010110011111111000
            0000000010110011100011011
            1111111000100101101011011
            1000001000110000100011001
            1011101011101000111111010
            1011101000111101100111110
            1011101011011011000010001
            1000001001101111110011010
            1111111011010010111100011

            """.ReplaceLineEndings("\n"), code.ToString());
    }

    /// Text, version, the mask with the lowest penalty, and the SHA-256 of the rows ("0" and "1",
    /// each row ending with a line feed) with that mask, with mask 0 and with mask 7.
    public static TheoryData<string, int, int, string, string, string> References => new()
    {
        {
            "HELLO WORLD", 1, 4,
            "3b8cac155a16d18735e826f7e760afef4b0228ff9c3d160ffba79502e238aa06",
            "cf24589f743b7c1ff522a639960f181ee8b27daa5b55302f6f87bf5c8486d908",
            "079c7eda931bad78f022a7fd6348d3cca79ef98433d60efb1f278035bdc8efb8"
        },
        {
            "https://mega.io", 2, 0,
            "f411746ea2099badabc41221e24c1c69da4f8c19dabe5c1f8cd2ffe874929a4d",
            "f411746ea2099badabc41221e24c1c69da4f8c19dabe5c1f8cd2ffe874929a4d",
            "d260a63621a1a2ee31c39f3a0caa397212d2d351048f38368ead772850255e19"
        },
        {
            // The otpauth address of two-factor authentication, as the Account page builds it.
            "otpauth://totp/MEGA:tester@example.invalid?secret=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP&issuer=MEGA", 6, 2,
            "717b4f8a73c9844e3a2a54f77448b535a23613a657bdecd8ae4cae6b024676b5",
            "4aa0f2bec90a41d334a64d2b13c8f6ce69e76f1d7caa7113c091ea7626325f99",
            "77a900dc645e1252944b32e606b8ed53dbaafd02801774f71f1b5ae3fa25bde3"
        },
        {
            // UTF-8 bytes.
            "Žluťoučký kůň ✓", 2, 4,
            "88ee0bcee692fd6f66531bd82ba5a88dcd01a74741e19d708e7b3888d09aac03",
            "e381360f7ef495c452c6b8e846c3413827be9e5f8f7354c0a3adc5319c3dc162",
            "dbba4a7c1b27f98fe71f0db2384850052c4646fe1207773b45275ed2ea0fa780"
        },
        {
            // Version information, and blocks of two lengths.
            new string('a', 150), 8, 1,
            "4ab95ce2b9191e1df583c16d7ca792dec6f894328a6d6ac18ee6609bd314db48",
            "281acf1d5eceb634bb43f8425d618c4d5cfd053268698b68054b91c89861632b",
            "d1fb5a08d96c5db49f89800761748e6d3d7c769faf4ba013443de4720655e73d"
        },
        {
            // The largest code: a 16-bit character count.
            Alphabet213, 10, 1,
            "e605df2995b7bbdb41480f12e87581f555e39706a7766ccf9050b767f7d815fa",
            "5c86714b1dc108913b8652295e02b76162b3496217c7b0c780672b54157b767b",
            "b6392dc7a5ee00e121daa6dda9c74cc77e80234dad18f8b46eeb8b2db98373b1"
        },
    };

    [Theory]
    [MemberData(nameof(References))]
    public void CodesMatchTheReference(string text, int version, int mask, string chosen, string mask0, string mask7)
    {
        var code = QrCode.Encode(text);
        Assert.NotNull(code);
        Assert.Equal(version, code.Version);
        Assert.Equal(version * 4 + 17, code.Size);
        Assert.Equal(mask0, Hash(QrCode.Encode(text, mask: 0)!));
        Assert.Equal(mask7, Hash(QrCode.Encode(text, mask: 7)!));
        Assert.Equal(mask, code.Mask);
        Assert.Equal(chosen, Hash(code));
    }

    [Fact]
    public void CapacityOfLevelM()
    {
        int[] bytes = [14, 26, 42, 62, 84, 106, 122, 152, 180, 213];
        for (int version = QrCode.MinVersion; version <= QrCode.MaxVersion; version++)
        {
            Assert.Equal(bytes[version - 1], QrCode.Capacity(version));
            Assert.Equal(version, QrCode.Encode(new byte[bytes[version - 1]])!.Version);
            if (version < QrCode.MaxVersion) Assert.Equal(version + 1, QrCode.Encode(new byte[bytes[version - 1] + 1])!.Version);
        }
        Assert.Null(QrCode.Encode(new byte[214]));
        Assert.Equal(1, QrCode.Encode("")!.Version);
    }

    /// The error correction codewords of the example in ISO/IEC 18004 ("HELLO WORLD", 1-M).
    [Fact]
    public void ReedSolomonMatchesTheStandard()
    {
        byte[] data = [32, 91, 11, 120, 209, 114, 220, 77, 67, 64, 236, 17, 236, 17, 236, 17];
        byte[] expected = [196, 35, 39, 119, 235, 215, 231, 226, 93, 23];
        Assert.Equal(expected, QrCode.ReedSolomonRemainder(data, QrCode.ReedSolomonDivisor(10)));
    }

    [Fact]
    public void ImageHasTheQuietZoneAndTheModules()
    {
        var code = QrCode.Encode("HELLO WORLD")!;
        byte[] image = code.ToBgra(moduleSize: 3, quietZone: 4, out int pixels);
        Assert.Equal((21 + 8) * 3, pixels);
        Assert.Equal(pixels * pixels * 4, image.Length);
        byte Blue(int x, int y) => image[(y * pixels + x) * 4];
        Assert.Equal(0xFF, Blue(0, 0)); // Quiet zone.
        Assert.Equal(0x00, Blue(12, 12)); // The top left module of the finder pattern.
        Assert.Equal(0x00, Blue(14, 14));
        Assert.Equal(0xFF, Blue(15, 15)); // Its light ring.
        Assert.All(Enumerable.Range(0, pixels * pixels), i => Assert.Equal(0xFF, image[i * 4 + 3]));
    }
}

public class AccountRulesTests
{
    [Fact]
    public void TheOtpAuthAddressIsTheOneOfTheMacOSApp()
    {
        Assert.Equal("otpauth://totp/MEGA:tester@example.invalid?secret=ABC234&issuer=MEGA",
                     DialogParts.OtpAuthUri("tester@example.invalid", "ABC234"));
        Assert.Equal("otpauth://totp/MEGA:MEGA?secret=ABC234&issuer=MEGA", DialogParts.OtpAuthUri(null, "ABC234"));
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData("123 456", "123456")]
    [InlineData("12-34-56-78", "123456")]
    [InlineData("abc", "")]
    [InlineData("١٢٣٤٥٦", "")] // Only ASCII digits: the code goes to MEGA as typed.
    public void CodesKeepSixDigits(string typed, string code) => Assert.Equal(code, OneTimeCode.Filter(typed));

    [Theory]
    [InlineData("current", "longenough", "longenough", "", false, true)]
    [InlineData("current", "short", "short", "", false, false)]
    [InlineData("current", "longenough", "different!", "", false, false)]
    [InlineData("", "longenough", "longenough", "", false, false)]
    [InlineData("current", "longenough", "longenough", "", true, false)] // Two-factor on: a code is needed.
    [InlineData("current", "longenough", "longenough", "123456", true, true)]
    [InlineData("current", "longenough", "longenough", "123", false, false)] // An optional code is complete or empty.
    [InlineData("current", "éééééééé", "éééééééé", "", false, true)] // Characters as people count them.
    public void PasswordChange(string current, string next, string repeated, string code, bool needsCode, bool allowed)
        => Assert.Equal(allowed, PasswordRules.CanChange(current, next, repeated, code, needsCode));
}

public class ContactTests
{
    [Fact]
    public void AvatarHueIsTheSumOfTheScalars()
    {
        // a @ b . c = 97 + 64 + 98 + 46 + 99 = 404, and 404 mod 360 = 44.
        Assert.Equal(44 / 360.0, Avatar.Hue("a@b.c"), 10);
        var color = Avatar.Color("a@b.c");
        Assert.Equal((255, 191, 163, 86), (color.A, color.R, color.G, color.B));
        // A character outside the BMP counts once, with its scalar value.
        Assert.Equal((0x1F600 % 360) / 360.0, Avatar.Hue("😀"), 10);
        Assert.Equal(0.0, Avatar.Hue(""));
    }

    [Theory]
    [InlineData(0.0, 255, 0, 0)]
    [InlineData(1 / 3.0, 0, 255, 0)]
    [InlineData(2 / 3.0, 0, 0, 255)]
    public void HsbPrimaries(double hue, byte r, byte g, byte b)
    {
        var color = Avatar.FromHsb(hue, 1, 1);
        Assert.Equal((r, g, b), (color.R, color.G, color.B));
    }

    [Fact]
    public void InitialIsTheFirstCharacterInUpperCase()
    {
        Assert.Equal("T", Avatar.Initial("tester@example.invalid"));
        Assert.Equal("É", Avatar.Initial("élodie@example.invalid"));
        Assert.Equal("?", Avatar.Initial(""));
    }

    [Theory]
    [InlineData("tester@example.invalid", true)]
    [InlineData("  tester@example.invalid  ", true)]
    [InlineData("tester", false)]
    [InlineData("@example.invalid", false)]
    [InlineData("tester@", false)]
    [InlineData("test er@example.invalid", false)]
    public void Invitations(string email, bool valid) => Assert.Equal(valid, EmailAddress.IsValid(email));

    [Fact]
    public void RequestsShowTheOtherPerson()
    {
        var created = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var incoming = RequestRow.From(new Engine.ContactRequestInfo(1, "from@example.invalid", "me@example.invalid", "Hi", created, false));
        var outgoing = RequestRow.From(new Engine.ContactRequestInfo(2, "me@example.invalid", "to@example.invalid", null, DateTimeOffset.MinValue, true));
        Assert.Equal("from@example.invalid", incoming.Email);
        Assert.Equal(created, incoming.Date);
        Assert.Equal("to@example.invalid", outgoing.Email);
        Assert.Null(outgoing.Date);
        Assert.True(outgoing.Outgoing);
    }
}
