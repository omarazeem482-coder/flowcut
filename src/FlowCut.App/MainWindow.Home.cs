using System;
using System.IO;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using FlowCut.Core.Model;

namespace FlowCut.App;

public sealed partial class MainWindow
{
    private static Color Hex(string h)
    {
        h = h.TrimStart('#');
        return Color.FromArgb(255, Convert.ToByte(h.Substring(0, 2), 16), Convert.ToByte(h.Substring(2, 2), 16), Convert.ToByte(h.Substring(4, 2), 16));
    }
    private static SolidColorBrush Brush(string h) => new(Hex(h));

    public void ShowHome() { BuildHome(); HomeHost.Visibility = Visibility.Visible; }
    public void HideHome() => HomeHost.Visibility = Visibility.Collapsed;

    private void Home_Click(object sender, RoutedEventArgs e) => ShowHome();

    private void NewProjectFromHome()
    {
        LoadProject(new Project(), null);
        HideHome();
    }

    private void BuildHome()
    {
        HomeHost.Children.Clear();
        HomeHost.ColumnDefinitions.Clear();
        HomeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(248) });
        HomeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // ---------------- sidebar ----------------
        var side = new Grid { Background = Brush("#0E0E13"), Padding = new Thickness(18, 24, 18, 18) };
        side.BorderBrush = Brush("#1E1E26"); side.BorderThickness = new Thickness(0, 0, 1, 0);
        var sideStack = new StackPanel { Spacing = 6 };
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(4, 0, 0, 26) };
        brand.Children.Add(new Image { Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri("ms-appx:///Assets/FlowCut.png")), Width = 26, Height = 26 });
        brand.Children.Add(new TextBlock { Text = "FlowCut", FontSize = 20, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        sideStack.Children.Add(brand);

        Button NavButton(string glyph, string text, bool active, Action onClick)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
            row.Children.Add(new TextBlock { Text = text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            var b = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 1, 0, 1),
                Background = active ? Brush("#20202A") : new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(8),
            };
            b.Click += (_, _) => onClick();
            return b;
        }
        sideStack.Children.Add(NavButton("", "Projects", true, ShowHome));
        sideStack.Children.Add(NavButton("", "Auto Edit", false, () => { NewProjectFromHome(); }));
        sideStack.Children.Add(NavButton("", "Settings", false, () => ShowMessage("Settings", "Settings live in the menu bar once you open a project.")));
        side.Children.Add(sideStack);
        Grid.SetColumn(side, 0);
        HomeHost.Children.Add(side);

        // ---------------- main ----------------
        var scroll = new ScrollViewer { Padding = new Thickness(36, 30, 36, 30) };
        Grid.SetColumn(scroll, 1);
        var main = new StackPanel { Spacing = 18 };
        main.Children.Add(new TextBlock { Text = "Start Creating", FontSize = 26, FontWeight = FontWeights.Bold });

        // top cards row
        var cards = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        // New Project (gradient)
        var grad = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        grad.GradientStops.Add(new GradientStop { Color = Hex("#6D8BFF"), Offset = 0 });
        grad.GradientStops.Add(new GradientStop { Color = Hex("#9B6BFF"), Offset = 1 });
        var npInner = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 10 };
        npInner.Children.Add(new FontIcon { Glyph = "", FontSize = 30 });
        npInner.Children.Add(new TextBlock { Text = "New Project", FontSize = 16, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        var newProj = new Button { Content = npInner, Width = 230, Height = 150, Background = grad, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(14) };
        newProj.Click += (_, _) => NewProjectFromHome();
        cards.Children.Add(newProj);

        (string Title, string Sub, string Glyph, string A, string B)[] feats =
        {
            ("Auto Captions", "Subtitle any clip", "", "#243B55", "#141E30"),
            ("Remove Background", "AI cut-outs", "", "#355C3A", "#17301B"),
            ("Templates & Text", "Start from a look", "", "#4A2E5E", "#231031"),
        };
        foreach (var f in feats)
        {
            var g2 = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
            g2.GradientStops.Add(new GradientStop { Color = Hex(f.A), Offset = 0 });
            g2.GradientStops.Add(new GradientStop { Color = Hex(f.B), Offset = 1 });
            var inner = new StackPanel { Padding = new Thickness(16), Spacing = 6, VerticalAlignment = VerticalAlignment.Bottom };
            inner.Children.Add(new FontIcon { Glyph = f.Glyph, FontSize = 22, HorizontalAlignment = HorizontalAlignment.Left });
            inner.Children.Add(new TextBlock { Text = f.Title, FontSize = 15, FontWeight = FontWeights.SemiBold });
            inner.Children.Add(new TextBlock { Text = f.Sub, FontSize = 12, Foreground = Brush("#B8B8C8") });
            var fb = new Button { Content = inner, Width = 210, Height = 150, Background = g2, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(14), HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, Padding = new Thickness(0) };
            fb.Click += (_, _) => NewProjectFromHome();
            cards.Children.Add(fb);
        }
        main.Children.Add(cards);

        // projects
        main.Children.Add(new TextBlock { Text = "Projects", FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        var recents = _settings.RecentProjects.Where(p => !string.IsNullOrWhiteSpace(p)).Take(12).ToList();
        if (recents.Count == 0)
        {
            main.Children.Add(new TextBlock { Text = "Your projects will appear here. Press New Project to start.", Foreground = Brush("#8A8A9A"), FontSize = 13 });
        }
        else
        {
            var grid = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 172, ItemHeight = 212 };
            foreach (var path in recents)
            {
                var thumb = new Border { Width = 160, Height = 160, Background = Brush("#1A1A22"), CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Left };
                thumb.Child = new FontIcon { Glyph = "", FontSize = 26, Foreground = Brush("#55556A"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var card = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 12, 12) };
                card.Children.Add(thumb);
                card.Children.Add(new TextBlock { Text = Path.GetFileNameWithoutExtension(path), FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                card.Children.Add(new TextBlock { Text = File.Exists(path) ? "Project" : "Missing file", FontSize = 11, Foreground = Brush("#8A8A9A") });
                var b = new Button { Content = card, Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
                var p = path;
                b.Click += async (_, _) => { HideHome(); await OpenPathAsync(p); };
                grid.Children.Add(b);
            }
            main.Children.Add(grid);
        }

        scroll.Content = main;
        HomeHost.Children.Add(scroll);
    }
}
