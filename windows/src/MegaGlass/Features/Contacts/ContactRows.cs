// SPDX-License-Identifier: GPL-3.0-only
using System.Globalization;
using System.Text;
using MegaGlass.Engine;
using Microsoft.UI.Xaml;

namespace MegaGlass.Features.Contacts;

public sealed record ContactRow(ulong Id, string Email)
{
    public string Initial => Avatar.Initial(Email);
    public Windows.UI.Color AvatarColor => Avatar.Color(Email);
}

/// A contact request: from someone (incoming) or from you (a sent invitation).
public sealed record RequestRow(ulong Id, string Email, string? Message, DateTimeOffset? Date, bool Outgoing)
{
    public string Initial => Avatar.Initial(Email);
    public Windows.UI.Color AvatarColor => Avatar.Color(Email);
    public Visibility MessageVisibility => string.IsNullOrEmpty(Message) ? Visibility.Collapsed : Visibility.Visible;

    public static RequestRow From(ContactRequestInfo request) => new(
        request.Handle,
        (request.Outgoing ? request.TargetEmail : request.SourceEmail) ?? "",
        request.Message,
        request.Created == DateTimeOffset.MinValue ? null : request.Created,
        request.Outgoing);
}

/// The round initial of a person, in a colour of its own (the same rule as the macOS app).
public static class Avatar
{
    public static string Initial(string email)
        => email.Length == 0 ? "?" : StringInfo.GetNextTextElement(email).ToUpper(CultureInfo.CurrentCulture);

    /// The hue is the sum of the Unicode scalar values modulo 360; saturation 0.55, brightness 0.75.
    public static double Hue(string email)
    {
        long sum = 0;
        foreach (Rune rune in email.EnumerateRunes()) sum = unchecked(sum + rune.Value);
        long degrees = sum % 360;
        if (degrees < 0) degrees += 360;
        return degrees / 360.0;
    }

    public static Windows.UI.Color Color(string email) => FromHsb(Hue(email), 0.55, 0.75);

    public static Windows.UI.Color FromHsb(double hue, double saturation, double brightness)
    {
        double h = hue * 6;
        int sector = (int)Math.Floor(h) % 6;
        double f = h - Math.Floor(h);
        double p = brightness * (1 - saturation);
        double q = brightness * (1 - f * saturation);
        double t = brightness * (1 - (1 - f) * saturation);
        (double r, double g, double b) = sector switch
        {
            0 => (brightness, t, p),
            1 => (q, brightness, p),
            2 => (p, brightness, t),
            3 => (p, q, brightness),
            4 => (t, p, brightness),
            _ => (brightness, p, q),
        };
        static byte Byte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);
        return Windows.UI.Color.FromArgb(255, Byte(r), Byte(g), Byte(b));
    }
}

public static class EmailAddress
{
    /// Something@something, with no spaces (after trimming).
    public static bool IsValid(string text)
    {
        string trimmed = text.Trim();
        int at = trimmed.IndexOf('@');
        return at > 0 && at < trimmed.Length - 1 && !trimmed.Any(char.IsWhiteSpace);
    }
}
