using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Wea.App;

namespace Wea.Fluent;

internal sealed partial class AppWindowNavigation
{
    TextBlock navigationBattery, navigationCellularBadge;
    FrameworkElement navigationTelemetry;
    SignalLevelGlyph navigationCell, navigationWifi;

    private FrameworkElement MakeNavigationTelemetry()
    {
        var stack = new StackPanel
        {
            Width = 42, Height = 38, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0), Background = Brushes.Transparent
        };
        var radio = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            Height = 14, Margin = new Thickness(0, 2, 0, 0) };
        navigationCell = new SignalLevelGlyph(false, 12, Brushes.White, Brushes.DarkGray)
            { Margin = new Thickness(1, 0, 1, 0), IsHitTestVisible = false };
        navigationWifi = new SignalLevelGlyph(true, 12, Brushes.White, Brushes.DarkGray)
            { Margin = new Thickness(1, 0, 1, 0), IsHitTestVisible = false };
        radio.Children.Add(navigationCell);
        navigationCellularBadge = new TextBlock
        {
            FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap,
            Visibility = Visibility.Collapsed
        };
        radio.Children.Add(navigationCellularBadge);
        radio.Children.Add(navigationWifi);
        navigationBattery = new TextBlock
        {
            FontSize = 10, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 1, 0, 0)
        };
        stack.Children.Add(radio);
        stack.Children.Add(navigationBattery);
        navigationTelemetry = stack;
        RefreshNavigationTelemetry();
        return stack;
    }

    private void RefreshNavigationTelemetry()
    {
        if (navigationTelemetry == null) return;
        var main = System.Windows.Application.Current?.MainWindow as MainWindow;
        var sample = main?.ReadNavigationTelemetry(transport, epoch.ToString(CultureInfo.InvariantCulture));
        var (_, battery, detail) = DeviceTelemetry.FormatCompact(sample);
        navigationBattery.Text = battery;
        navigationCell.SetLevel(sample?.CellularLevel);
        navigationCellularBadge.Text = DeviceTelemetry.CellularBadge(sample);
        navigationCellularBadge.Visibility = navigationCellularBadge.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        navigationWifi.Visibility = DeviceTelemetry.ShowWifi(sample) ? Visibility.Visible : Visibility.Collapsed;
        navigationWifi.SetLevel(DeviceTelemetry.WifiLevel(sample?.WifiDbm));
        navigationBattery.Foreground = sample?.Charging == true ? Brushes.MediumAquamarine
            : sample?.BatteryPercent != null ? Brushes.White : Brushes.DarkGray;
        if (!Equals(navigationTelemetry.ToolTip, detail))
        {
            navigationTelemetry.ToolTip = detail;
            AutomationProperties.SetName(navigationTelemetry, detail);
        }
    }
}