// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace MegaGlass.Features.Settings;

/// A setting as in Windows Settings: an icon, a title, a description and the control on the
/// right, on a card. The Settings and Account pages use it.
[ContentProperty(Name = nameof(Action))]
public sealed partial class SettingCard : UserControl
{
    private readonly FontIcon icon = new() { FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 18, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock title = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock description = new() { Visibility = Visibility.Collapsed };
    private readonly ContentPresenter action = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };

    public SettingCard()
    {
        title.Style = (Style)Application.Current.Resources["BodyTextBlockStyle"];
        description.Style = (Style)Application.Current.Resources["SecondaryTextStyle"];
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, description } };
        var grid = new Grid { MinHeight = 44 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(texts, 1);
        Grid.SetColumn(action, 2);
        grid.Children.Add(icon);
        grid.Children.Add(texts);
        grid.Children.Add(action);
        base.Content = new Border { Style = (Style)Application.Current.Resources["CardStyle"], Child = grid };
        IsTabStop = false;
    }

    /// A Segoe Fluent Icons glyph.
    public string Glyph
    {
        get => icon.Glyph;
        set
        {
            icon.Glyph = value;
            icon.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public string Header
    {
        get => title.Text;
        set
        {
            title.Text = value;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, value);
        }
    }

    public string Description
    {
        get => description.Text;
        set
        {
            description.Text = value;
            description.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// The control on the right.
    public object? Action
    {
        get => action.Content;
        set => action.Content = value;
    }
}

/// Segoe Fluent Icons glyphs of the account, contacts and settings pages that UI/Platform.cs
/// does not have.
public static class SettingGlyphs
{
    public const string Power = "";
    public const string Notification = "";
    public const string Speed = "";
    public const string Processing = "";
    public const string Key = "";
    public const string History = "";
    public const string AddFriend = "";
    public const string Send = "";
    public const string More = "";
    public const string Code = "";
    public const string Library = "";
    public const string Accept = "";
    public const string Mail = "";
}
