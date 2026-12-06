// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Globalization;
using MegaGlass.Engine;
using MegaGlass.Model;
using MegaGlass.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.CleanUp;

/// Finds the files of a folder with smart filters, and moves the ones you choose to the
/// Rubbish Bin. It never deletes for good.
public sealed partial class CleanUpDialog : ContentDialog
{
    private enum Step { Review, Confirm, Moving, Done }

    private readonly AppModel app;
    private readonly ulong folder;
    private readonly string folderName;
    private readonly CancellationTokenSource cancel = new();
    private readonly (TypeGroup Group, CheckBox Box)[] typeBoxes;
    private List<CleanUpCandidate> candidates = [];
    private List<CleanUpRow> rows = [];
    private Step step = Step.Review;
    private bool scanned;
    /// Set while code changes the filter controls: the controls must not start a refresh.
    private bool applying;
    /// Set while Select All or Select None changes the rows: one summary update at the end.
    private bool bulk;

    public CleanUpDialog(AppModel app, ulong folder, string folderName)
    {
        this.app = app;
        this.folder = folder;
        this.folderName = folderName;
        InitializeComponent();
        typeBoxes =
        [
            (TypeGroup.Images, TypeImages), (TypeGroup.Videos, TypeVideos), (TypeGroup.Audio, TypeAudio),
            (TypeGroup.Documents, TypeDocuments), (TypeGroup.Archives, TypeArchives), (TypeGroup.Other, TypeOther),
        ];
        ShowStep(Step.Review);
        PrimaryButtonClick += OnPrimaryClick;
        CloseButtonClick += OnCloseClick;
        // The files are on their way to the Rubbish Bin: Escape must not leave a half run.
        Closing += (_, args) => { if (step == Step.Moving) args.Cancel = true; };
        // Closing the dialog cancels the scan.
        Closed += (_, _) => cancel.Cancel();
        Opened += (_, _) => Scan().Forget();
    }

    // MARK: Scan

    private async Task Scan()
    {
        var engine = app.Engine;
        var token = cancel.Token;
        ulong handle = folder;
        var progress = new Progress<int>(count => ScanText.Text = $"Reading the folder… {Files(count)}");
        try
        {
            // Off the UI thread: a large tree has many folders.
            candidates = await Task.Run(() => CleanUpScan.Run(engine, handle, progress, token), token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            ScanPanel.Visibility = Visibility.Collapsed;
            Fail("The folder was not read", error.Message);
            return;
        }
        ScanRing.IsActive = false;
        ScanRing.Visibility = Visibility.Collapsed;
        ScanText.Text = $"{Files(candidates.Count)} in this folder";
        FilterPanel.IsEnabled = true;
        scanned = true;
        Refresh();
    }

    private void Fail(string title, string message)
    {
        Failure.Title = title;
        Failure.Message = message;
        Failure.IsOpen = true;
        ShowStep(Step.Done);
    }

    // MARK: Filter

    private CleanUpFilter ReadFilter() => new()
    {
        Types = typeBoxes.Where(t => t.Box.IsChecked == true).Select(t => t.Group).ToHashSet(),
        IncludeSubfolders = SubfoldersBox.IsChecked == true,
        LargerThanMb = Number(LargerBox),
        SmallerThanMb = Number(SmallerBox),
        ShorterThanSeconds = Number(ShorterBox),
        LongerThanSeconds = Number(LongerBox),
        NotChangedDays = Number(OlderBox) is { } days ? (int)Math.Clamp(Math.Ceiling(days), 1, 36500) : null,
        Name = NameBox.Text,
        DuplicatesOnly = DuplicatesBox.IsChecked == true,
    };

    /// A number above zero, or null (no rule).
    private static double? Number(TextBox box)
        => double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out double value)
           && double.IsFinite(value) && value > 0 ? value : null;

    private void ShowFilter(CleanUpFilter filter)
    {
        applying = true;
        foreach (var (group, box) in typeBoxes) box.IsChecked = filter.Types.Contains(group);
        SubfoldersBox.IsChecked = filter.IncludeSubfolders;
        LargerBox.Text = NumberText(filter.LargerThanMb);
        SmallerBox.Text = NumberText(filter.SmallerThanMb);
        ShorterBox.Text = NumberText(filter.ShorterThanSeconds);
        LongerBox.Text = NumberText(filter.LongerThanSeconds);
        OlderBox.Text = NumberText(filter.NotChangedDays);
        NameBox.Text = filter.Name;
        DuplicatesBox.IsChecked = filter.DuplicatesOnly;
        applying = false;
        Refresh();
    }

    private static string NumberText(double? value) => value?.ToString("0.##", CultureInfo.CurrentCulture) ?? "";

    private void OnQuickClick(object sender, RoutedEventArgs e)
    {
        if (!scanned) return;
        ShowFilter(((sender as FrameworkElement)?.Tag as string) switch
        {
            "images" => CleanUpFilter.Images,
            "videos" => CleanUpFilter.ShortVideos,
            "large" => CleanUpFilter.LargeFiles,
            "old" => CleanUpFilter.OldFiles,
            "duplicates" => CleanUpFilter.Duplicates,
            _ => new CleanUpFilter(),
        });
    }

    private void OnFilterClick(object sender, RoutedEventArgs e)
    {
        if (!applying) Refresh();
    }

    private void OnFilterText(object sender, TextChangedEventArgs e)
    {
        if (!applying) Refresh();
    }

    /// Filters in memory: no new scan. All new matches are checked.
    private void Refresh()
    {
        if (!scanned || step != Step.Review) return;
        var filter = ReadFilter();
        var result = CleanUpFilter.Find(candidates, filter, DateTimeOffset.Now);
        rows = result.Matches.Select(m => new CleanUpRow(m, result.Originals.GetValueOrDefault(m.Handle))).ToList();
        foreach (var row in rows) row.PropertyChanged += OnRowChanged;
        ResultList.ItemsSource = rows;
        EmptyText.Text = filter.HasRule ? "No files match." : "Choose a filter to find files.";
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectAllButton.IsEnabled = SelectNoneButton.IsEnabled = rows.Count > 0;
        UpdateSummary();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!bulk && e.PropertyName == nameof(CleanUpRow.Checked)) UpdateSummary();
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => SetAll(true);
    private void OnSelectNoneClick(object sender, RoutedEventArgs e) => SetAll(false);

    private void SetAll(bool value)
    {
        bulk = true;
        foreach (var row in rows) row.Checked = value;
        bulk = false;
        UpdateSummary();
    }

    private (int Count, long Size) Checked()
    {
        int count = 0;
        long size = 0;
        foreach (var row in rows)
        {
            if (!row.IsOn) continue;
            count++;
            size += row.Item.Size;
        }
        return (count, size);
    }

    private void UpdateSummary()
    {
        var (count, size) = Checked();
        SummaryText.Text = $"{Files(count)} · {Format.Bytes(size)}";
        if (step == Step.Review) IsPrimaryButtonEnabled = count > 0;
    }

    private static string Files(int count) => count == 1 ? "1 file" : $"{count.ToString("N0", CultureInfo.CurrentCulture)} files";

    // MARK: Steps

    private void ShowStep(Step next)
    {
        step = next;
        ReviewPanel.Visibility = next == Step.Review ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPanel.Visibility = next == Step.Confirm ? Visibility.Visible : Visibility.Collapsed;
        MovingPanel.Visibility = next == Step.Moving ? Visibility.Visible : Visibility.Collapsed;
        switch (next)
        {
            case Step.Review:
                Title = $"Clean Up “{folderName}”";
                PrimaryButtonText = "Move to Rubbish Bin";
                CloseButtonText = "Cancel";
                IsPrimaryButtonEnabled = scanned && Checked().Count > 0;
                break;
            case Step.Confirm:
                var (count, size) = Checked();
                Title = $"Move {Files(count)} to the Rubbish Bin?";
                ConfirmText.Text = count == 1
                    ? $"It uses {Format.Bytes(size)}. You can restore it from the Rubbish Bin. To free the space, empty the Rubbish Bin."
                    : $"They use {Format.Bytes(size)}. You can restore them from the Rubbish Bin. To free the space, empty the Rubbish Bin.";
                PrimaryButtonText = "Move to Rubbish Bin";
                CloseButtonText = "Cancel";
                IsPrimaryButtonEnabled = true;
                break;
            case Step.Moving:
                IsPrimaryButtonEnabled = false;
                CloseButtonText = "";
                break;
            default:
                IsPrimaryButtonEnabled = false;
                CloseButtonText = "Close";
                break;
        }
    }

    private void OnPrimaryClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // The dialog stays open: the next step shows in it.
        args.Cancel = true;
        if (step == Step.Review && Checked().Count > 0) ShowStep(Step.Confirm);
        else if (step == Step.Confirm) Move().Forget();
    }

    private void OnCloseClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Cancel in the question goes back to the review.
        if (step != Step.Confirm) return;
        args.Cancel = true;
        ShowStep(Step.Review);
    }

    // MARK: Move

    private async Task Move()
    {
        var handles = rows.Where(r => r.IsOn).Select(r => r.Item.Handle).ToList();
        if (handles.Count == 0)
        {
            ShowStep(Step.Review);
            return;
        }
        int total = handles.Count;
        MovingBar.Maximum = total;
        MovingBar.Value = 0;
        MovingText.Text = $"Moving 0 of {total}…";
        ShowStep(Step.Moving);
        var progress = new Progress<int>(done =>
        {
            MovingBar.Value = done;
            MovingText.Text = $"Moving {done} of {total}…";
        });
        var result = await app.MoveCleanUpToRubbish(handles, progress);
        step = Step.Done;
        if (result.Error is { } error)
        {
            string moved = result.Moved == 1 ? "1 file was" : $"{result.Moved} files were";
            Fail("The files were not moved", $"{error.Message} {moved} moved to the Rubbish Bin before the error.");
            return;
        }
        if (!result.Stopped)
        {
            app.Notify(result.Moved == 1 ? "Moved 1 file to the Rubbish Bin" : $"Moved {result.Moved} files to the Rubbish Bin", Glyphs.Delete);
        }
        Hide();
    }
}
