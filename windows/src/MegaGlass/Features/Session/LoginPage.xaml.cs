// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using MegaGlass.Engine;
using MegaGlass.Features.Account;
using MegaGlass.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MegaGlass.Features.Session;

/// Email and password, then the code of the authenticator app when the account asks for it.
/// The account load shows on its own screen (LoadingAccountView).
public sealed partial class LoginPage : UserControl
{
    private readonly AppModel app;
    private bool needsCode;
    private bool busy;
    /// The failure of the last login from this page (the session's startup message otherwise).
    private string? error;

    public LoginPage(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        OneTimeCode.Attach(CodeBox, code =>
        {
            UpdateState();
            if (code.Length == OneTimeCode.Length) Submit();
        });
        Loaded += OnLoaded;
        Unloaded += (_, _) => app.Session.PropertyChanged -= OnSessionChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        app.Session.PropertyChanged -= OnSessionChanged;
        app.Session.PropertyChanged += OnSessionChanged;
        UpdateState();
        (needsCode ? (Control)CodeBox : EmailBox).Focus(FocusState.Programmatic);
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Session.StartupMessage) or nameof(Session.Phase)) UpdateState();
    }

    private bool CanSubmit => needsCode
        ? OneTimeCode.IsComplete(CodeBox.Text)
        : EmailBox.Text.Contains('@') && PasswordField.Password.Length > 0;

    private void UpdateState()
    {
        CredentialsPanel.Visibility = needsCode ? Visibility.Collapsed : Visibility.Visible;
        CodePanel.Visibility = needsCode ? Visibility.Visible : Visibility.Collapsed;
        GuestButton.Visibility = needsCode ? Visibility.Collapsed : Visibility.Visible;
        RegisterLink.Visibility = needsCode ? Visibility.Collapsed : Visibility.Visible;
        BackButton.Visibility = needsCode ? Visibility.Visible : Visibility.Collapsed;
        SubmitText.Text = needsCode ? "Verify" : "Log in";
        SubmitButton.IsEnabled = !busy && CanSubmit;
        // The fields stay enabled while the request runs (Submit does nothing then): a disabled
        // field gives its focus to the next button, and a second Enter would press Back or
        // "Open MEGA links without logging in" in the middle of the login.
        GuestButton.IsEnabled = BackButton.IsEnabled = RegisterLink.IsEnabled = !busy;
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        // A login with no network waits until MEGA answers: Cancel stops it.
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        // A failure of this page first; otherwise why the last session ended or did not start.
        string? message = error ?? app.Session.StartupMessage;
        Message.Message = message ?? "";
        Message.Severity = error is not null ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
        Message.IsOpen = message is not null;
    }

    private async void Submit()
    {
        if (!CanSubmit || busy) return;
        busy = true;
        error = null;
        app.Session.StartupMessage = null;
        UpdateState();
        try
        {
            await app.Session.SignIn(EmailBox.Text.Trim(), PasswordField.Password, needsCode ? CodeBox.Text : null);
            PasswordField.Password = "";
        }
        catch (MegaFailure failure) when (failure.NeedsTwoFactorCode)
        {
            needsCode = true;
            CodeBox.Text = "";
            busy = false;
            UpdateState();
            CodeBox.Focus(FocusState.Programmatic);
        }
        catch (OperationCanceledException)
        {
            // Stopped with Cancel, on this page or while the account loaded: no error. The focus
            // must not go from the hidden Cancel button to the next button.
            (needsCode ? (Control)CodeBox : PasswordField).Focus(FocusState.Programmatic);
        }
        catch (Exception failure)
        {
            error = failure.Message;
            CodeBox.Text = "";
        }
        finally
        {
            busy = false;
            UpdateState();
            if (error is not null) (needsCode ? (Control)CodeBox : PasswordField).Focus(FocusState.Programmatic);
        }
    }

    private void OnSubmitClick(object sender, RoutedEventArgs e) => Submit();

    private void OnSubmitKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        Submit();
    }

    /// Enter in the email field goes on to the password while it is empty.
    private void OnEmailKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        if (PasswordField.Password.Length == 0) PasswordField.Focus(FocusState.Keyboard);
        else Submit();
    }

    private void OnEmailChanged(object sender, TextChangedEventArgs e) => UpdateState();

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => UpdateState();

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        needsCode = false;
        CodeBox.Text = "";
        error = null;
        UpdateState();
        PasswordField.Focus(FocusState.Programmatic);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (busy) app.Session.CancelLoading().Forget();
    }

    private void OnGuestClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        app.Session.IsGuest = true;
        app.ShowOpenLinks = true;
    }

    private void OnMessageClosed(InfoBar sender, object args)
    {
        if (error is not null) error = null;
        else app.Session.StartupMessage = null;
        UpdateState();
    }
}
