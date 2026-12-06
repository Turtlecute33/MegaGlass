// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MegaGlass.Features.Browser;


/// Makes public links, with the options of the official apps: the key apart, an expiry date
/// and a password (Pro accounts).
internal sealed partial class LinkDialog : ContentDialog
{
    private readonly AppModel app;
    private readonly IReadOnlyList<NodeItem> items;
    private readonly StackPanel lines = new() { Spacing = 6 };
    private readonly ProgressRing progress = new() { Width = 16, Height = 16, IsActive = true, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly InfoBar failure = new() { Severity = InfoBarSeverity.Error, IsClosable = true };
    private readonly CheckBox separateKey = new() { Content = "Send the decryption key separately" };
    private readonly CheckBox expiry = new() { Content = "Expiry date" };
    private readonly CalendarDatePicker expiryDate = new() { Header = "Expires", Visibility = Visibility.Collapsed };
    private readonly CheckBox password = new() { Content = "Password protection" };
    private readonly PasswordBox passwordBox = new() { PlaceholderText = "Password", Width = 260 };
    private readonly Button protect = new() { Content = "Protect" };
    private readonly StackPanel passwordRow = new() { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };

    private IReadOnlyList<string> links = [];
    private IReadOnlyList<string> protectedLinks = [];
    private DateTimeOffset expiryDay = DateTimeOffset.Now.Date.AddDays(7);
    /// The exact expiry of an existing link: it stays while its day is chosen.
    private DateTimeOffset? keptExpiry;
    private bool exporting;
    private int exportRevision;
    private bool busy;

    public LinkDialog(AppModel app, IReadOnlyList<NodeItem> items)
    {
        this.app = app;
        this.items = items;
        Title = items.Count == 1 ? $"Link to “{items[0].Name}”" : $"Links to {items.Count} items";
        CloseButtonText = "Done";
        DefaultButton = ContentDialogButton.Primary;

        bool paid = app.Session.Account?.IsPaid == true;
        expiry.IsEnabled = paid;
        password.IsEnabled = paid;
        expiryDate.MinDate = DateTimeOffset.Now.Date;
        expiryDate.Date = expiryDay;
        protect.IsEnabled = false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(passwordBox, "Password");
        passwordRow.Children.Add(passwordBox);
        passwordRow.Children.Add(protect);
        failure.IsOpen = false;

        separateKey.Click += (_, _) => Render();
        expiry.Click += (_, _) =>
        {
            expiryDate.Visibility = expiry.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            RequestExport();
        };
        expiryDate.DateChanged += (_, args) =>
        {
            if (args.NewDate is not { } date)
            {
                expiryDate.Date = expiryDay;
                return;
            }
            if (date.Date == expiryDay.Date) return;
            expiryDay = date.Date;
            if (expiry.IsChecked == true) RequestExport();
        };
        password.Click += (_, _) =>
        {
            passwordRow.Visibility = UsePassword ? Visibility.Visible : Visibility.Collapsed;
            protectedLinks = [];
            Render();
        };
        passwordBox.PasswordChanged += (_, _) =>
        {
            protectedLinks = [];
            Render();
        };
        protect.Click += (_, _) => Protect().Forget();
        passwordBox.KeyDown += (_, e) =>
        {
            // Enter protects the links; it must not copy them.
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            if (protect.IsEnabled) Protect().Forget();
        };

        // Not selectable: only the Copy buttons keep the keys on this PC and out of the
        // clipboard history.
        var linkBox = new Border
        {
            Style = (Style)Application.Current.Resources["CardStyle"],
            MinHeight = 48,
            // Many links scroll: the options below must stay in the dialog (it does not scroll).
            Child = new StackPanel { Spacing = 6, Children = { progress, new ScrollViewer { MaxHeight = 180, Content = lines } } },
        };
        var content = new StackPanel
        {
            Width = 480,
            Spacing = 10,
            Children = { failure, linkBox, separateKey, expiry, expiryDate, password, passwordRow },
        };
        if (!paid)
        {
            content.Children.Add(new TextBlock
            {
                Text = "Expiry dates and passwords need a Pro account.",
                Style = (Style)Application.Current.Resources["SecondaryTextStyle"],
            });
        }
        Content = content;

        PrimaryButtonClick += (_, args) =>
        {
            // The dialog stays open: you can copy the key next.
            args.Cancel = true;
            if (SeparateKey && !UsePassword) Copy(LinkPresentation.WithoutKeys(links), "Link copied, without the key");
            else Copy(Display, "Copied");
        };
        SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            Copy(LinkPresentation.Keys(links), "Key copied");
        };
        Opened += async (_, _) =>
        {
            // Start from the expiry of an existing link: an export without a date makes it permanent.
            var handles = items.Select(i => i.Id).ToList();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long earliest = await EngineQueue.Run<long>(
                () => handles.Select(app.Engine.LinkExpiryNow).Where(t => t > now).DefaultIfEmpty(0L).Min());
            if (earliest > 0)
            {
                keptExpiry = DateTimeOffset.FromUnixTimeSeconds(earliest);
                expiryDay = keptExpiry.Value.ToLocalTime().Date;
                expiryDate.Date = expiryDay;
                expiry.IsChecked = true;
                expiryDate.Visibility = Visibility.Visible;
            }
            RequestExport();
        };
        Render();
    }

    private bool SeparateKey => separateKey.IsChecked == true;
    private bool UsePassword => password.IsChecked == true;
    private bool UseExpiry => expiry.IsChecked == true;

    private IReadOnlyList<string> Display => LinkPresentation.Lines(links, protectedLinks, UsePassword, SeparateKey);

    private void Copy(IReadOnlyList<string> text, string message)
    {
        if (text.Count == 0) return;
        // The copy fails when another app holds the clipboard: then "Copied" would be false.
        if (!Pasteboard.Copy(string.Join("\r\n", text)))
        {
            app.Notify("The clipboard is not available. Try again.", Glyphs.Warning);
            return;
        }
        app.Notify(message, Glyphs.Copy);
    }

    private void Render()
    {
        lines.Children.Clear();
        foreach (string line in Display)
        {
            lines.Children.Add(new TextBlock
            {
                Text = line,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 2,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = false,
            });
        }
        progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        separateKey.IsEnabled = !UsePassword;
        bool apart = SeparateKey && !UsePassword;
        PrimaryButtonText = apart ? (links.Count == 1 ? "Copy link" : "Copy links") : "Copy";
        IsPrimaryButtonEnabled = Display.Count > 0 && !busy;
        // Two copies, so the key can go by another channel.
        SecondaryButtonText = apart ? (links.Count == 1 ? "Copy key" : "Copy keys") : "";
        IsSecondaryButtonEnabled = links.Count > 0 && !busy;
        protect.IsEnabled = passwordBox.Password.Length >= 4 && !busy && links.Count > 0;
    }

    private void RequestExport()
    {
        exportRevision++;
        protectedLinks = [];
        links = [];
        failure.IsOpen = false;
        if (exporting)
        {
            Render();
            return;
        }
        exporting = true;
        busy = true;
        Render();
        // Serialize server changes. Cancelling the waiter cannot undo an export already sent to
        // MEGA, so export the newest options after each confirmation.
        ExportLatest().Forget();
    }

    private async Task ExportLatest()
    {
        try
        {
            var session = app.Session;
            var generation = session.Generation;
            while (session.Generation == generation && session.IsSignedIn && !session.IsSigningOut)
            {
                int revision = exportRevision;
                // The link works until the end of the chosen day. An existing expiry on that day stays.
                DateTimeOffset? date = !UseExpiry ? null
                    : keptExpiry is { } kept && kept.ToLocalTime().Date == expiryDay.Date ? kept
                    : new DateTimeOffset(expiryDay.Date.AddDays(1).AddSeconds(-1));
                var result = new List<string>();
                try
                {
                    foreach (var item in items)
                    {
                        var request = await app.Engine.Export(item.Id, date);
                        if (session.Generation != generation || session.IsSigningOut) return;
                        if (revision != exportRevision) break;
                        if (request.Link is { } link) result.Add(link);
                    }
                }
                catch (Exception error)
                {
                    if (revision == exportRevision)
                    {
                        Fail("The link was not created", error.Message);
                        return;
                    }
                }
                if (revision == exportRevision)
                {
                    links = result;
                    return;
                }
            }
        }
        finally
        {
            exporting = false;
            busy = false;
            Render();
        }
    }

    private async Task Protect()
    {
        if (busy || !UsePassword || links.Count == 0) return;
        busy = true;
        Render();
        try
        {
            var original = links;
            string secret = passwordBox.Password;
            int revision = exportRevision;
            var result = new List<string>();
            foreach (string link in original)
            {
                // The failure shows here: an alert of the window waits until this dialog closes.
                string? value;
                try
                {
                    value = (await app.Engine.EncryptLink(link, secret)).Text;
                }
                catch (Exception error)
                {
                    Fail("The link was not protected", error.Message);
                    return;
                }
                if (value is null)
                {
                    Fail("The link was not protected", "MEGA did not return a protected link.");
                    return;
                }
                result.Add(value);
            }
            if (!UsePassword || secret != passwordBox.Password || revision != exportRevision) return;
            protectedLinks = result;
        }
        finally
        {
            if (!exporting) busy = false;
            Render();
        }
    }

    private void Fail(string title, string message)
    {
        failure.Title = title;
        failure.Message = message;
        failure.IsOpen = true;
    }
}
