using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Controllers.Telemetry;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.WPF.Settings;
using LenovoLegionToolkit.WPF.Windows;
using LenovoLegionToolkit.WPF.Windows.Dashboard;
using LenovoLegionToolkit.WPF.Windows.Utils;

namespace LenovoLegionToolkit.WPF.Utils;

/// <summary>
/// Hidden diagnostics mode (--ui-snapshot=&lt;folder&gt;): keeps the main window off-screen, visits each page,
/// renders it and the overlay to PNG files, then exits. Lets UI changes be checked without the app ever
/// appearing on the desktop.
/// </summary>
public static class UiSnapshot
{
    public static bool IsActive { get; private set; }

    private static readonly string[] Pages = ["dashboard", "modes", "monitor", "battery", "settings"];

    public static void PrepareMainWindow(Window window)
    {
        IsActive = true;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Left = -32000;
        window.Top = 0;
        window.Width = 1180;
        window.Height = 900;
    }

    public static async Task RunAsync(MainWindow window, string folder)
    {
        Directory.CreateDirectory(folder);
        try
        {
            await Task.Delay(2500);
            foreach (var page in Pages)
            {
                window.NavigateTo(page);
                await Task.Delay(1800);
                Save(window, Path.Combine(folder, $"page_{page}.png"));
                SaveFullPage(window, Path.Combine(folder, $"full_{page}.png"));

                if (page != "modes")
                    continue;

                Descendants<Button>(window).FirstOrDefault(b => AutomationProperties.GetName(b) == "Edit Cool")?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Task.Delay(600);
                SaveFullPage(window, Path.Combine(folder, "full_modes_editor.png"));
            }

            var keybinds = new KeybindSettingsWindow { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false, Left = -32000 };
            keybinds.Show();
            await Task.Delay(600);
            Save(keybinds, Path.Combine(folder, "window_keybinds.png"));
            keybinds.Close();

            await SaveOverlaysAsync(folder);
            await SaveTrayAsync(window, folder);

            window.Width = window.MinWidth;
            foreach (var page in new[] { "dashboard", "modes", "monitor" })
            {
                window.NavigateTo(page);
                await Task.Delay(1200);
                Descendants<Wpf.Ui.Controls.Button>(window).FirstOrDefault(b => b.IsVisible && AutomationProperties.GetName(b) == "Back")?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Task.Delay(300);
                SaveFullPage(window, Path.Combine(folder, $"narrow_{page}.png"));
            }
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(folder, "error.txt"), ex.ToString());
        }
    }

    private static async Task SaveTrayAsync(MainWindow window, string folder)
    {
        var popup = await StatusWindow.CreateAsync();
        popup.Left = -32000;
        popup.Show();
        await Task.Delay(500);
        Save(popup, Path.Combine(folder, "tray_popup.png"));
        popup.Close();

        if (window.TrayMenu is not { } menu)
            return;

        // Opening it would show it on the desktop; a second menu is not needed either, so lay this one out by hand.
        menu.Resources = App.Current.Resources;
        menu.ApplyTemplate();
        menu.Measure(new Size(600, 2000));
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();
        await Task.Delay(300);
        Save(window, menu, Path.Combine(folder, "tray_menu.png"));
    }

    private static async Task SaveOverlaysAsync(string folder)
    {
        if (App.OverlayWindow is not { } overlay)
            return;

        var settings = IoCContainer.Resolve<DashboardSettings>().Store;
        foreach (var entry in settings.ResolveOverlayMetrics())
            entry.Enabled = true;

        foreach (var layout in Enum.GetValues<OverlayLayout>())
        {
            foreach (var labels in new[] { true, false })
            {
                settings.OverlayLayout = layout;
                settings.OverlayShowLabels = labels;
                overlay.ApplySettings();
                overlay.Peek(TimeSpan.FromSeconds(30));
                await Task.Delay(700);
                Save(overlay, Path.Combine(folder, $"overlay_{layout}_{(labels ? "labels" : "plain")}.png"));
            }
        }
    }

    /// <summary>A gaming laptop under load, so pages and overlay show realistic values without reading hardware.</summary>
    public static TelemetrySnapshot SampleTelemetry() => new()
    {
        Timestamp = DateTime.Now,
        Sensors = new SensorsData(
            new SensorData(64, 100, 4300, 4800, -1, -1, 84, 100, 3200, 5000),
            new SensorData(97, 100, 1905, 2370, 8000, 8000, 86, 87, 3400, 5000)),
        Battery = Battery.GetBatteryInformation(),
        Adapter = PowerAdapterStatus.Disconnected,
        BatteryWatts = -42.6,
        BatteryWattsAvg1Min = -39.8,
        BatteryWattsAvg5Min = -37.1,
        RuntimeAtAverage = TimeSpan.FromMinutes(96),
        PowerMode = PowerModeState.GodMode,
        Limits = new PowerLimitSummary(55, 80, 80, 15, 100) { CpuTemperatureLimit = 90, GpuTemperatureLimit = 87 },
        LimitsBatteryCapped = true,
        ProfileName = "Cool",
        Cooling = CoolingLevel.Cool,
        MemoryUsedPercent = 71,
        MemoryUsedGb = 11.3,
        MemoryTotalGb = 15.7
    };

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }

    /// <summary>The whole scrollable page, not only the part that fits in the window.</summary>
    private static void SaveFullPage(Window window, string path)
    {
        var content = Descendants<ScrollViewer>(window)
            .Where(s => s.IsVisible)
            .OrderByDescending(s => s.ActualWidth * s.ActualHeight)
            .Select(s => s.Content as FrameworkElement)
            .FirstOrDefault(c => c is not null);
        if (content is not null)
            Save(window, content, path);
    }

    private static void Save(Window window, string path)
    {
        if (window.Content is FrameworkElement root)
            Save(window, root, path);
    }

    private static void Save(Window window, FrameworkElement root, string path)
    {
        if (root.ActualWidth < 1 || root.ActualHeight < 1)
            return;

        var dpi = VisualTreeHelper.GetDpi(root);
        var width = (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY);

        // Paint the theme background first: windows with Mica/transparency would otherwise render on black.
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var background = window.TryFindResource("ApplicationBackgroundBrush") as Brush ?? Brushes.Gray;
            dc.DrawRectangle(background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            var area = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            dc.DrawRectangle(new VisualBrush(root) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = area }, null, area);
        }

        var bitmap = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
