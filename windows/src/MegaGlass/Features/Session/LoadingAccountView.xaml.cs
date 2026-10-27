// SPDX-License-Identifier: GPL-3.0-only
using System.ComponentModel;
using System.Globalization;
using MegaGlass.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MegaGlass.Features.Session;

/// "Loading your Cloud Drive", with the share of the account that has loaded when the engine
/// knows it, and Cancel.
public sealed partial class LoadingAccountView : UserControl
{
    private readonly AppModel app;
    private bool cancelling;

    public LoadingAccountView(AppModel app)
    {
        this.app = app;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            app.Session.PropertyChanged -= OnSessionChanged;
            app.Session.PropertyChanged += OnSessionChanged;
            Update();
        };
        Unloaded += (_, _) => app.Session.PropertyChanged -= OnSessionChanged;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Session.LoadProgress)) Update();
    }

    private void Update()
    {
        if (app.Session.LoadProgress is { } progress)
        {
            Progress.IsIndeterminate = false;
            Progress.Value = progress;
            Percent.Text = progress.ToString("P0", CultureInfo.CurrentCulture);
            Percent.Visibility = Visibility.Visible;
        }
        else
        {
            Progress.IsIndeterminate = true;
            Percent.Visibility = Visibility.Collapsed;
        }
        CancelButton.IsEnabled = !cancelling;
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (cancelling) return;
        cancelling = true;
        Update();
        try
        {
            await app.Session.CancelLoading();
        }
        finally
        {
            cancelling = false;
            Update();
        }
    }
}
