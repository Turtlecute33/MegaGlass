// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.ObjectModel;
using System.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Links;
using MegaGlass.Features.Settings;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace MegaGlass.Features.Contacts;

/// The contacts of the account, the requests from other people (accept, decline or ignore) and
/// the invitations that you sent (remind or cancel). The lists load again when the engine says
/// that contacts or requests changed.
public sealed partial class ContactsPage : UserControl
{
    /// MegaContactRequest::REPLY_ACTION_*.
    private const int ReplyAccept = 0, ReplyDeny = 1, ReplyIgnore = 2;
    /// MegaContactRequest::INVITE_ACTION_*.
    private const int InviteAdd = 0, InviteDelete = 1, InviteRemind = 2;

    private readonly AppModel app;
    private readonly ObservableCollection<ContactRow> contacts = [];
    private readonly ObservableCollection<RequestRow> incoming = [];
    private readonly ObservableCollection<RequestRow> outgoing = [];
    /// The newest read wins: an older one that finishes later is dropped.
    private int load;
    private bool loaded;

    public ContactsPage(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        // The buttons and menus of the rows find their contact or request through DataContext.
        RepeaterRows.KeepDataContext(ContactList);
        RepeaterRows.KeepDataContext(IncomingList);
        RepeaterRows.KeepDataContext(OutgoingList);
        ContactList.ItemsSource = contacts;
        IncomingList.ItemsSource = incoming;
        OutgoingList.ItemsSource = outgoing;
        Loaded += (_, _) =>
        {
            app.Engine.PropertyChanged -= OnEngineChanged;
            app.Engine.PropertyChanged += OnEngineChanged;
            Load().Forget();
        };
        Unloaded += (_, _) => app.Engine.PropertyChanged -= OnEngineChanged;
    }

    private void OnEngineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MegaEngine.ContactsRevision)) Load().Forget();
    }

    private async Task Load()
    {
        int current = ++load;
        var generation = app.Session.Generation;
        var engine = app.Engine;
        List<ContactRow> contactRows;
        List<RequestRow> requestRows;
        try
        {
            // The lists take the engine lock: not on the UI thread.
            (contactRows, requestRows) = await EngineQueue.Run(() =>
            {
                var (users, requests) = engine.ContactsNow();
                var visible = users.Where(u => u.Visibility == ContactInfo.VisibilityVisible)
                                   .Select(u => new ContactRow(u.Handle, u.Email))
                                   .OrderBy(c => c.Email, StringComparer.OrdinalIgnoreCase)
                                   .ThenBy(c => c.Email, StringComparer.Ordinal)
                                   .ToList();
                return (visible, requests.Select(RequestRow.From).ToList());
            });
        }
        catch (Exception error)
        {
            if (current != load) return;
            loaded = true;
            UpdateSections();
            app.Show(error, "The contacts did not load");
            return;
        }
        if (current != load || generation != app.Session.Generation) return;
        Replace(contacts, contactRows);
        Replace(incoming, requestRows.Where(r => !r.Outgoing));
        Replace(outgoing, requestRows.Where(r => r.Outgoing));
        loaded = true;
        UpdateSections();
    }

    private static void Replace<T>(ObservableCollection<T> list, IEnumerable<T> items)
    {
        var next = items.ToList();
        if (list.SequenceEqual(next)) return;
        list.Clear();
        foreach (var item in next) list.Add(item);
    }

    private void UpdateSections()
    {
        IncomingSection.Visibility = incoming.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OutgoingSection.Visibility = outgoing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Below the requests, the contacts get the space of a new section.
        ContactsHeader.Margin = new Thickness(1, incoming.Count > 0 ? 24 : 4, 0, 6);
        ContactsLoading.IsActive = !loaded;
        ContactsLoading.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = loaded && contacts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // MARK: Requests

    private void OnAcceptClick(object sender, RoutedEventArgs e) => Reply(sender, ReplyAccept).Forget();
    private void OnDeclineClick(object sender, RoutedEventArgs e) => Reply(sender, ReplyDeny).Forget();
    private void OnIgnoreClick(object sender, RoutedEventArgs e) => Reply(sender, ReplyIgnore).Forget();

    private async Task Reply(object sender, int action)
    {
        if ((sender as FrameworkElement)?.DataContext is not RequestRow request) return;
        var buttons = ((sender as FrameworkElement)?.Parent as Panel)?.Children.OfType<Control>().ToList() ?? [];
        SetEnabled(buttons, false);
        try
        {
            await app.Engine.ReplyContactRequest(request.Id, action);
        }
        catch (MegaFailure failure) when (failure.Code == MegaError.NoEnt)
        {
            // The request is gone already (answered on another device).
            Load().Forget();
        }
        catch (Exception error)
        {
            app.Show(error, "The request was not answered");
        }
        finally
        {
            SetEnabled(buttons, true);
        }
    }

    private static void SetEnabled(List<Control> controls, bool enabled)
    {
        foreach (var control in controls) control.IsEnabled = enabled;
    }

    private void OnRemindClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RequestRow request) Invite(request.Email, InviteRemind).Forget();
    }

    private void OnCancelInvitationClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RequestRow request) Invite(request.Email, InviteDelete).Forget();
    }

    private async Task Invite(string email, int action)
    {
        try
        {
            await app.Engine.InviteContact(email, action);
            if (action == InviteAdd) app.Notify("Invitation sent", SettingGlyphs.Send);
        }
        catch (Exception error)
        {
            app.Show(error, action == InviteAdd ? "The invitation was not sent" : "The invitation was not changed");
        }
    }

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            Header = "Email",
            PlaceholderText = "name@example.com",
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            InputScope = new InputScope { Names = { new InputScopeName(InputScopeNameValue.EmailSmtpAddress) } },
        };
        var dialog = new ContentDialog
        {
            Title = "Invite a contact",
            Content = new StackPanel
            {
                Width = 340,
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "MEGA sends an invitation to this email address.", TextWrapping = TextWrapping.Wrap },
                    box,
                },
            },
            PrimaryButtonText = "Send invitation",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = EmailAddress.IsValid(box.Text);
        dialog.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        if (await Dialogs.Show(dialog, XamlRoot) != ContentDialogResult.Primary || !EmailAddress.IsValid(box.Text)) return;
        await Invite(box.Text.Trim(), InviteAdd);
    }

    // MARK: Contacts

    private MenuFlyout ContactMenu(ContactRow contact)
    {
        var copy = new MenuFlyoutItem { Text = "Copy email", Icon = new FontIcon { Glyph = Glyphs.Copy } };
        copy.Click += (_, _) => Pasteboard.Copy(contact.Email);
        var remove = new MenuFlyoutItem { Text = "Remove contact…", Icon = new FontIcon { Glyph = Glyphs.Delete } };
        remove.Click += (_, _) => ConfirmRemove(contact).Forget();
        return new MenuFlyout { Items = { copy, new MenuFlyoutSeparator(), remove } };
    }

    private void OnContactMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ContactRow contact } button) ContactMenu(contact).ShowAt(button);
    }

    private void OnContactContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ContactRow contact } element) return;
        args.Handled = true;
        var menu = ContactMenu(contact);
        if (args.TryGetPosition(element, out var point)) menu.ShowAt(element, new FlyoutShowOptions { Position = point });
        else menu.ShowAt(element);
    }

    private async Task ConfirmRemove(ContactRow contact)
    {
        if (App.MainWindow is not { } window) return;
        if (!await window.Confirm($"Remove {contact.Email}?",
                "Folders that you share with this contact, and folders that this contact shares with you, stop being shared.",
                "Remove contact", "Cancel", destructive: true))
        {
            return;
        }
        try
        {
            await app.Engine.RemoveContact(contact.Email);
        }
        catch (MegaFailure failure) when (failure.Code == MegaError.NoEnt)
        {
            // Not a contact any more.
            Load().Forget();
        }
        catch (Exception error)
        {
            app.Show(error, "The contact was not removed");
        }
    }
}
