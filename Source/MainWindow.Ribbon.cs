using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using AudionSyncTools.Core;

namespace AudionSyncTools;

public partial class MainWindow
{
    bool _ribbonOpen;

    void WireRibbon()
    {
        RibbonToggle.Click += (_, _) => ToggleRibbon();
        RibbonPin.Click += (_, _) =>
        {
            _settings.RibbonPinned = RibbonPin.IsChecked == true;
            _ribbonOpen = true;
            _settings.Save();
            UpdateRibbon();
        };
        TerminalMenu.Click += (_, _) =>
        {
            var menu = new MenuFlyout();
            foreach (var target in TerminalTargets())
            {
                var item = new MenuItem { Header = target.Caption.Replace("_", "__") };
                ToolTip.SetTip(item, target.Desc);
                item.Click += (_, _) => OpenTerminal(target);
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = Lang.T("Нет целей. Укажи адреса в SETUP."), IsEnabled = false });
            menu.ShowAt(TerminalMenu);
        };
        RouteChoice.Click += (_, _) =>
        {
            var menu = new MenuFlyout();
            foreach (var button in RouteStrip.Children.OfType<ToggleButton>())
            {
                var item = new MenuItem { Header = button.Content, ToggleType = MenuItemToggleType.Radio,
                    IsChecked = button.IsChecked == true };
                ToolTip.SetTip(item, ToolTip.GetTip(button));
                item.Click += (_, _) => button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                menu.Items.Add(item);
            }
            menu.ShowAt(RouteChoice);
        };
        WorkspaceHeader.SizeChanged += (_, _) => FitRoutes();
        SectionRow.SizeChanged += (_, _) => FitRoutes();
        RibbonControls.SizeChanged += (_, _) => FitRoutes();
        UpdateRibbon();
    }

    // Include every configured target, even routers without a file panel.
    static Target[] TerminalTargets() => Targets.Read().ToArray();

    void ToggleRibbon()
    {
        _ribbonOpen = !BarFrame.IsVisible;
        if (!_ribbonOpen && _settings.RibbonPinned)
        {
            _settings.RibbonPinned = false;
            _settings.Save();
        }
        UpdateRibbon();
        if (!_ribbonOpen) _active.FocusList();
    }

    void UpdateRibbon()
    {
        bool canFold = _section is "transport" or "tunnel";
        RibbonControls.IsVisible = canFold && !_settingsOpen;
        bool expanded = _ribbonOpen || _settings.RibbonPinned;
        BarFrame.IsVisible = !_settingsOpen && (!canFold || expanded);
        RibbonToggle.IsChecked = expanded;
        RibbonArrow.Content = Hairline.Sign(expanded ? "chevron-up" : "chevron-down");
        RibbonPin.IsChecked = _settings.RibbonPinned;
        FitRoutes();
    }

    void FitRoutes()
    {
        // Measure the labels even when the row itself has been folded into its menu.
        var space = WorkspaceHeader.Bounds.Width - SectionRow.Bounds.Width
            - (RibbonControls.IsVisible ? RibbonControls.Bounds.Width + 6 : 0) - 48;
        double required = 0;
        foreach (var c in RouteStrip.Children)
        {
            c.Measure(Avalonia.Size.Infinity);
            required += c.DesiredSize.Width;
        }
        RouteStrip.IsVisible = space >= required;
        RouteChoice.IsVisible = !RouteStrip.IsVisible;
    }

    void UpdateRouteChoice()
    {
        var current = RouteStrip.Children.OfType<ToggleButton>().FirstOrDefault(b => b.IsChecked == true);
        RouteChoice.Content = (current?.Content as string ?? Lang.T("МАРШРУТЫ")) + "  ▾";
    }
}