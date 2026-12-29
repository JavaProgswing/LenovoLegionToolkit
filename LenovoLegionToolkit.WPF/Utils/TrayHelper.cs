using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Automation;
using LenovoLegionToolkit.Lib.Automation.Pipeline;
using LenovoLegionToolkit.Lib.Controllers.Profiles;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Assets;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Windows;
using LenovoLegionToolkit.WPF.Windows.Utils;
using Wpf.Ui.Common;
using MenuItem = Wpf.Ui.Controls.MenuItem;

namespace LenovoLegionToolkit.WPF.Utils;

public class TrayHelper : IDisposable
{
    private const string MODE_TAG = "mode";
    private const string AUTOMATION_TAG = "automation";

    private readonly ThemeManager _themeManager = IoCContainer.Resolve<ThemeManager>();
    private readonly AutomationProcessor _automationProcessor = IoCContainer.Resolve<AutomationProcessor>();

    private readonly ContextMenu _contextMenu = new()
    {
        FontSize = 14
    };

    private readonly Action _bringToForeground;

    private NotifyIcon? _notifyIcon;

    public TrayHelper(Action bringToForeground, bool trayTooltipEnabled)
    {
        _bringToForeground = bringToForeground;

        InitializeStaticItems();

        var notifyIcon = new NotifyIcon
        {
            Icon = AssetResources.icon,
            Text = Resource.AppName
        };

        if (trayTooltipEnabled)
            notifyIcon.ToolTipWindow = async () => await StatusWindow.CreateAsync();

        notifyIcon.ContextMenu = _contextMenu;
        notifyIcon.OnClick += (_, _) => _bringToForeground();
        _notifyIcon = notifyIcon;

        _themeManager.ThemeApplied += ThemeManager_ThemeApplied;
    }

    public async Task InitializeAsync()
    {
        var pipelines = await _automationProcessor.GetPipelinesAsync();
        pipelines = pipelines.Where(p => p.Trigger is null).ToList();
        SetAutomationItems(pipelines);

        _automationProcessor.PipelinesChanged += AutomationProcessor_PipelinesChanged;
    }

    /// <summary>For the UI snapshot.</summary>
    public ContextMenu Menu => _contextMenu;

    private void ThemeManager_ThemeApplied(object? sender, EventArgs e) => _contextMenu.Resources = App.Current.Resources;

    private void AutomationProcessor_PipelinesChanged(object? sender, List<AutomationPipeline> pipelines) =>
        _contextMenu.Dispatcher.BeginInvoke(() => SetAutomationItems(pipelines));

    /// <summary>What people open this menu for comes first: the modes, one click each. Pages are left to the window.</summary>
    private void InitializeStaticItems()
    {
        _contextMenu.Items.Add(new Separator { Tag = MODE_TAG });

        var overlayMenuItem = AddItem(string.Empty, SymbolRegular.DataUsage24, App.ToggleStatsOverlay);

        AddItem(Resource.SettingsPage_Title, SymbolRegular.Settings24, async () =>
        {
            _bringToForeground();

            // The window may still be on its way out of the tray.
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            (App.Current.MainWindow as MainWindow)?.NavigateTo("settings");
        });
        AddItem($"{Resource.Open} {Resource.AppName}", SymbolRegular.Open24, _bringToForeground).FontWeight = FontWeights.SemiBold;

        _contextMenu.Items.Add(new Separator());

        AddItem("Restart", SymbolRegular.ArrowSync24, async () => await App.Current.RestartAppAsync());
        AddItem("Exit", SymbolRegular.Power24, async () => await App.Current.ShutdownAsync());

        void Refresh()
        {
            overlayMenuItem.Header = App.IsStatsOverlayVisible ? "Hide overlay" : "Show overlay";
            BuildModeItems();
        }

        Refresh();
        _contextMenu.Opened += (_, _) => Refresh();
    }

    private MenuItem AddItem(string header, SymbolRegular icon, Action action)
    {
        var item = new MenuItem { SymbolIcon = icon, Header = header };
        item.Click += (_, _) =>
        {
            _contextMenu.IsOpen = false;
            action();
        };
        _contextMenu.Items.Add(item);
        return item;
    }

    private void BuildModeItems()
    {
        foreach (var old in _contextMenu.Items.OfType<MenuItem>().Where(i => MODE_TAG.Equals(i.Tag)).ToArray())
            _contextMenu.Items.Remove(old);

        var controller = IoCContainer.Resolve<PowerProfileController>();
        var activeId = controller.ActiveProfile?.Id;
        var index = 0;

        foreach (var profile in controller.Profiles)
        {
            var active = profile.Id == activeId;
            var item = new MenuItem
            {
                SymbolIcon = ProfileVisuals.Icon(profile.Kind),
                Header = active ? $"{profile.Name}  ✓" : profile.Name,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Tag = MODE_TAG
            };
            item.Click += async (_, _) =>
            {
                _contextMenu.IsOpen = false;
                try
                {
                    await Task.Run(() => controller.ApplyAsync(profile));
                }
                catch (Exception ex)
                {
                    Log.Instance.Trace($"Switching mode from the tray failed.", ex);
                }
            };
            _contextMenu.Items.Insert(index++, item);
        }
    }

    /// <summary>Quick actions go below the modes, with their own separator.</summary>
    private void SetAutomationItems(List<AutomationPipeline> pipelines)
    {
        foreach (var item in _contextMenu.Items.OfType<Control>().Where(mi => AUTOMATION_TAG.Equals(mi.Tag)).ToArray())
            _contextMenu.Items.Remove(item);

        pipelines = pipelines.Where(p => p.Trigger is null).ToList();
        if (pipelines.Count == 0)
            return;

        var index = _contextMenu.Items.OfType<Control>().TakeWhile(i => MODE_TAG.Equals(i.Tag)).Count();

        foreach (var pipeline in pipelines)
        {
            var icon = Enum.TryParse<SymbolRegular>(pipeline.IconName, out var iconParsed)
                ? iconParsed
                : SymbolRegular.Play24;

            var item = new MenuItem
            {
                SymbolIcon = icon,
                Header = pipeline.Name ?? Resource.Unnamed,
                Tag = AUTOMATION_TAG
            };
            item.Click += async (_, _) =>
            {
                try
                {
                    await _automationProcessor.RunNowAsync(pipeline);
                }
                catch (Exception ex)
                {
                    Log.Instance.Trace($"Quick action from the tray failed.", ex);
                }
            };

            _contextMenu.Items.Insert(index++, item);
        }

        _contextMenu.Items.Insert(index, new Separator { Tag = AUTOMATION_TAG });
    }
    public void MakeVisible()
    {
        if (_notifyIcon is null)
            return;

        _notifyIcon.Visible = true;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);

        _themeManager.ThemeApplied -= ThemeManager_ThemeApplied;
        _automationProcessor.PipelinesChanged -= AutomationProcessor_PipelinesChanged;

        if (_notifyIcon is not null)
            _notifyIcon.Visible = false;

        _notifyIcon?.Dispose();
        _notifyIcon = null;
    }
}
