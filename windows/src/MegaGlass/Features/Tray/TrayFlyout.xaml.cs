// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace MegaGlass.Features.Tray;

/// The content of the status flyout: transfers and speeds, the syncs, the storage, and the
/// buttons of the macOS menu bar window.
public sealed partial class TrayFlyout : UserControl
{
    public TrayStatus Status { get; }

    public event Action? OpenRequested;
    public event Action? PauseRequested;
    public event Action? QuitRequested;
    public event Action? CloseRequested;

    public TrayFlyout(TrayStatus status)
    {
        Status = status;
        InitializeComponent();
        KeyDown += OnKeyDown;
    }

    /// Keyboard users start on the main action.
    public void FocusFirst() => OpenButton.Focus(FocusState.Programmatic);

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        CloseRequested?.Invoke();
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => OpenRequested?.Invoke();

    private void OnPauseClick(object sender, RoutedEventArgs e) => PauseRequested?.Invoke();

    private void OnQuitClick(object sender, RoutedEventArgs e) => QuitRequested?.Invoke();

    /// The storage bar turns orange, then red, as the account fills up.
    public static Brush UsageBrush(double fraction)
        => (Brush)Application.Current.Resources[fraction > 0.9 ? "SystemFillColorCriticalBrush"
                                                : fraction > 0.75 ? "SystemFillColorCautionBrush" : "MegaRedBrush"];

    public static string PauseTip(string label) => label == "Resume" ? "Resume all transfers" : "Pause all transfers";
}
