// SPDX-License-Identifier: GPL-3.0-only
using MegaGlass.Engine;
using MegaGlass.Features.Browser;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.Sync;

/// Adds a two-way sync (a folder on this PC and a folder in MEGA) or a backup (a folder on this
/// PC, copied to Backups in MEGA).
public sealed partial class AddSyncDialog : ContentDialog
{
    /// What you chose; it stays while the dialog closes to show the MEGA folder picker.
    private sealed class Choice
    {
        public string? Local;
        public ulong? Remote;
        public string RemoteName = "";
    }

    private readonly AppModel app;
    private readonly int type;
    private readonly Choice choice;
    private readonly TextBlock localText = new() { TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock remoteText = new() { TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly InfoBar errorBar = new() { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
    private readonly ProgressRing progress = new() { IsActive = false, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left };
    private bool busy;

    /// The dialog closed so that the MEGA folder picker can show (WinUI shows one dialog at a time).
    private bool ChoosingRemote { get; set; }

    private bool IsBackup => type == MegaEngine.SyncTypeBackup;

    private AddSyncDialog(AppModel app, int type, Choice choice)
    {
        this.app = app;
        this.type = type;
        this.choice = choice;
        Title = IsBackup ? "Add backup" : "Add sync";
        PrimaryButtonText = IsBackup ? "Back up" : "Sync";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        PrimaryButtonClick += OnPrimaryClick;

        var content = new StackPanel { Spacing = 16, MinWidth = 420 };
        content.Children.Add(new TextBlock
        {
            Text = IsBackup ? "The folder is copied to Backups in MEGA. Changes in MEGA do not change this PC."
                            : "Changes in either folder go to the other folder.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        });
        content.Children.Add(Row("Folder on this PC", localText, ChooseLocal));
        if (!IsBackup) content.Children.Add(Row("Folder in MEGA", remoteText, ChooseRemote));
        content.Children.Add(errorBar);
        content.Children.Add(progress);
        Content = content;
        Update();
    }

    /// Shows the dialog until you add the sync or cancel.
    public static async Task Run(AppModel app, int type, XamlRoot root)
    {
        var choice = new Choice();
        while (true)
        {
            var dialog = new AddSyncDialog(app, type, choice);
            await Dialogs.Show(dialog, root);
            if (!dialog.ChoosingRemote) return;
            if (await FolderPicker(app, root) is not { } handle) continue;
            choice.Remote = handle;
            // The node path takes the engine lock: not on the UI thread.
            string? path = await EngineQueue.Run(() => app.Engine.NodePathNow(handle));
            choice.RemoteName = LocalFileSafety.DisplayName(path ?? "Folder");
        }
    }

    private static async Task<ulong?> FolderPicker(AppModel app, XamlRoot root)
    {
        try
        {
            return await FolderPickerDialog.Pick(app, root, "Choose a folder in MEGA", "Choose");
        }
        catch (Exception error)
        {
            app.Show(error, "The folder picker did not open");
            return null;
        }
    }

    private static Grid Row(string label, TextBlock value, Action choose)
    {
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var title = new TextBlock { Text = label, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] };
        var button = new Button { Content = "Choose…" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"Choose the {label.ToLowerInvariant()}");
        button.Click += (_, _) => choose();
        Grid.SetColumnSpan(title, 2);
        Grid.SetRow(value, 1);
        Grid.SetRow(button, 1);
        Grid.SetColumn(button, 1);
        grid.Children.Add(title);
        grid.Children.Add(value);
        grid.Children.Add(button);
        return grid;
    }

    private void Update()
    {
        var secondary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var primary = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        localText.Text = choice.Local ?? "None";
        localText.Foreground = choice.Local is null ? secondary : primary;
        ToolTipService.SetToolTip(localText, choice.Local);
        remoteText.Text = choice.Remote is null ? "None" : choice.RemoteName;
        remoteText.Foreground = choice.Remote is null ? secondary : primary;
        ToolTipService.SetToolTip(remoteText, choice.Remote is null ? null : choice.RemoteName);
        IsPrimaryButtonEnabled = !busy && choice.Local is not null && (IsBackup || choice.Remote is not null);
        progress.IsActive = busy;
        progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ChooseLocal()
    {
        if (busy) return;
        string? folder;
        try
        {
            folder = await Pickers.PickFolder(app.MainWindowHandle?.Invoke() ?? 0, "Choose");
        }
        catch (Exception error)
        {
            // An async void method: an exception from the picker would end the app.
            errorBar.Title = "The folder picker did not open";
            errorBar.Message = error.Message;
            errorBar.IsOpen = true;
            return;
        }
        if (folder is null) return;
        choice.Local = folder;
        errorBar.IsOpen = false;
        Update();
    }

    private void ChooseRemote()
    {
        if (busy) return;
        ChoosingRemote = true;
        Hide();
    }

    private async void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (choice.Local is not { } local) return;
        // The dialog stays open until the engine answers: a problem shows in it.
        var deferral = args.GetDeferral();
        busy = true;
        errorBar.IsOpen = false;
        Update();
        try
        {
            await app.Syncs.Add(type, local, IsBackup ? null : choice.Remote);
            app.Notify(IsBackup ? "Backup added" : "Sync added", IsBackup ? Glyphs.Backup : Glyphs.Sync);
        }
        catch (Exception error)
        {
            args.Cancel = true;
            errorBar.Title = IsBackup ? "The backup was not added" : "The sync was not added";
            errorBar.Message = error.Message;
            errorBar.IsOpen = true;
        }
        finally
        {
            busy = false;
            Update();
            deferral.Complete();
        }
    }
}
