// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.Account;

/// The 6-digit codes of an authenticator app.
public static class OneTimeCode
{
    public const int Length = 6;

    /// The digits of `text`, at most 6 (a pasted "123 456" becomes "123456").
    public static string Filter(string text)
    {
        var digits = new System.Text.StringBuilder(Length);
        foreach (char c in text)
        {
            if (!char.IsAsciiDigit(c)) continue;
            digits.Append(c);
            if (digits.Length == Length) break;
        }
        return digits.ToString();
    }

    public static bool IsComplete(string code) => code.Length == Length && code.All(char.IsAsciiDigit);

    /// Keeps only the digits in `box` (as the macOS fields do) and calls `changed` with the code.
    public static void Attach(TextBox box, Action<string>? changed = null)
    {
        box.InputScope = new Microsoft.UI.Xaml.Input.InputScope
        {
            Names = { new Microsoft.UI.Xaml.Input.InputScopeName(Microsoft.UI.Xaml.Input.InputScopeNameValue.Number) },
        };
        box.TextChanged += (_, _) =>
        {
            string filtered = Filter(box.Text);
            if (filtered != box.Text)
            {
                box.Text = filtered; // Raises TextChanged again with the filtered text.
                box.SelectionStart = filtered.Length;
                return;
            }
            changed?.Invoke(filtered);
        };
    }
}
