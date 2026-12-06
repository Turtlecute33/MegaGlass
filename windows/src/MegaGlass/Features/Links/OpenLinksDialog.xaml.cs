// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.Links;

/// Paste one or many links; each one opens in its own session. Link-protector links go to Bypass.
public sealed partial class OpenLinksDialog : ContentDialog
{
    private readonly AppModel app;

    public OpenLinksDialog(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        PrimaryButtonClick += (_, _) => app.HandleIncoming(LinksBox.Text, LinkSource.Paste);
        CloseButtonClick += (_, _) =>
        {
            // Opened from the login screen with no links: back to the login.
            if (app.Links.Sessions.Count == 0 && !app.Session.IsSignedIn) app.Session.IsGuest = false;
        };
        Opened += (_, _) => LinksBox.Focus(FocusState.Programmatic);
    }

    /// MEGA links and protector links: both open from here.
    private int Found
    {
        get
        {
            var sorted = LinkSorter.Sort(LinksBox.Text, app.Settings.ProtectorHosts.ToHashSet());
            return sorted.Mega.Count + sorted.Protected.Count;
        }
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        int found = Found;
        FoundText.Text = found == 1 ? "1 link" : $"{found} links";
        IsPrimaryButtonEnabled = found > 0;
    }

    private async void OnPasteClick(object sender, RoutedEventArgs e)
    {
        if (await Pasteboard.ReadText() is not { Length: > 0 } text) return;
        string current = LinksBox.Text;
        LinksBox.Text = current + (current.Length == 0 || current.EndsWith('\r') || current.EndsWith('\n') ? "" : "\r") + text;
        LinksBox.SelectionStart = LinksBox.Text.Length;
    }
}
