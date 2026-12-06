// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace MegaGlass.Features.Browser;

/// Asks for a name: a new folder, a rename.
public static class NameDialog
{
    /// The trimmed name, or null when you cancel. `selectStem`: selects the name without its
    /// extension, as File Explorer does for a rename.
    public static async Task<string?> Ask(XamlRoot root, string title, string action, string initial,
                                          bool selectStem = false, string placeholder = "Name")
    {
        var box = new TextBox { Text = initial, PlaceholderText = placeholder, MinWidth = 320 };
        AutomationProperties.SetName(box, placeholder);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        string Trimmed() => box.Text.Trim();
        // MEGA names cannot hold a slash: it separates the parts of a path.
        bool Valid() => Trimmed().Length > 0 && !Trimmed().Contains('/');
        dialog.IsPrimaryButtonEnabled = Valid();
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = Valid();
        bool submitted = false;
        box.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter || !Valid()) return;
            e.Handled = true;
            submitted = true;
            dialog.Hide();
        };
        dialog.Opened += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            int stem = selectStem ? Path.GetFileNameWithoutExtension(initial).Length : 0;
            box.Select(0, stem > 0 ? stem : initial.Length);
        };
        var result = await Dialogs.Show(dialog, root);
        return (submitted || result == ContentDialogResult.Primary) && Valid() ? Trimmed() : null;
    }
}
