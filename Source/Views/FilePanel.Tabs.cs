using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AudionSyncTools.Core;

namespace AudionSyncTools.Views;

public partial class FilePanel
{
    enum ReadState { Unknown, Loading, Ready, Failed, Cancelled }

    // A tab belongs to one source. Only names and paths travel through its history.
    sealed record Place(string Path, string? Cursor);
    sealed record Trail(Place[] Back, Place[] Forward);
    sealed class FolderTab(string path)
    {
        public string Path = path;
        public string? Cursor;
        public string? LastRead;
        public Sources.Binding? Target;
        public bool ConfirmTarget;
        public ReadState State;
        public string Detail = "";
        public Trail History = new([], []);
        (Place Origin, Trail History)? _pending;

        public void Forget()
        {
            _pending = null;
            History = new([], []);
            Cursor = LastRead = null;
        }

        public void Rollback()
        {
            if (_pending is not { } before) return;
            History = before.History;
            Path = before.Origin.Path;
            Cursor = before.Origin.Cursor;
            _pending = null;
        }

        public void Commit() => _pending = null;

        static Place[] Push(Place[] stack, Place here) =>
            stack.Length < 60 ? [.. stack, here] : [.. stack.AsSpan(1), here];

        public void Visit(string next)
        {
            if (next == Path) return;
            // Another direct jump replaces an unfinished read, even on the same machine.
            Rollback();
            if (next == Path || LastRead == null && State != ReadState.Failed) return;
            var here = new Place(Path, Cursor);
            _pending = (here, History);
            History = new(Push(History.Back, here), []);
        }

        public Place? Travel(bool forward)
        {
            if (State == ReadState.Cancelled && _pending is { } cancelled)
            {
                Rollback();
                return cancelled.Origin;
            }
            var from = forward ? History.Forward : History.Back;
            if (from.Length == 0) return null;
            var here = new Place(Path, Cursor);
            _pending ??= (here, History);
            History = forward ? new(Push(History.Back, here), from[..^1])
                              : new(from[..^1], Push(History.Forward, here));
            return from[^1];
        }
    }

    sealed class FolderGroup(string root)
    {
        public readonly List<FolderTab> Tabs = [new FolderTab(root)];
        public int Index;
        public FolderTab Active => Tabs[Index];
    }

    // Only locations live here. Rows, marks, requests and credentials never follow a tab.
    Dictionary<string, FolderGroup> _locations = new();
    FolderGroup Group
    {
        get
        {
            if (!_locations.TryGetValue(SourceKey, out var group))
                _locations[SourceKey] = group = new FolderGroup(Sources.Get(SourceKey).Root);
            return group;
        }
    }

    public event Action<Target>? MachineTerminalAsked;
    public event Action<FilePanel>? RouteFailed;

    public bool CanUseListing => _locations.TryGetValue(SourceKey, out var group)
        && (group.Active.State == ReadState.Ready || ShowingFound)
        && group.Active.Path == Path && group.Active.Target?.Current == true;

    public bool CancelReading()
    {
        if (!_locations.TryGetValue(SourceKey, out var group) || group.Active.State != ReadState.Loading) return false;
        _reading?.Cancel();
        _pathRequest?.Cancel();
        _problem = Lang.T("Чтение отменено");
        Show([], null);
        TabState(ReadState.Cancelled, _problem);
        return true;
    }

    // Only the visible tab can have a live request. A route change may re-read it.
    // Replacing a source under the same name requires an explicit retry or root.
    public void CheckLocation(bool retryFailed = false)
    {
        if (!_locations.TryGetValue(SourceKey, out var group)) return;
        var tab = group.Active;
        var now = Sources.Capture(SourceKey);
        if (now == null || tab.Target is { } old && (old.Source != now.Source || old.Data != now.Data))
        {
            RejectTarget();
            return;
        }
        if (tab.ConfirmTarget) return;
        if (tab.Target != now || retryFailed && tab.State == ReadState.Failed)
        {
            if (ShowingFound) _foundTitle = "";
            Reload();
        }
    }

    void AcceptTarget()
    {
        var tab = Group.Active;
        if (!tab.ConfirmTarget && (tab.Target == null ||
            tab.Target.Source == Sources.Capture(SourceKey)?.Source && tab.Target.Data == DataRoot.Path_)) return;
        tab.Target = null;
        tab.ConfirmTarget = false;
        tab.Forget();
        tab.State = ReadState.Unknown;
        _shownKey = _foundTitle = "";
        Show([], null);
    }

    void RejectTarget()
    {
        _reading?.Cancel();
        _pathRequest?.Cancel();
        var tab = Group.Active;
        tab.ConfirmTarget = true;
        tab.Forget();
        _foundTitle = "";
        _problem = Lang.T(Sources.All.ContainsKey(SourceKey) ? "Подключение изменилось. Проверьте путь." : "Источник недоступен");
        Show([], null);
        BuildCrumbs();
        TabState(ReadState.Failed, $"{DateTime.Now:HH:mm} · {_problem}");
    }

    void WireTabs()
    {
        SourceHost.SizeChanged += (_, _) => FitSources();
        MoreSources.Click += (_, _) => OpenSourceMenu();
        NewTabButton.Click += (_, _) => NewFolderTab();
        RetryTab.Click += (_, _) => { ReloadNow(); FocusList(); };
        RootTab.Click += (_, _) => OpenRoot(SourceKey);
        TabScroll.SizeChanged += (_, _) => RevealTab();
        TabScroll.PointerWheelChanged += (_, e) =>
        {
            if (TabScroll.Extent.Width <= TabScroll.Viewport.Width || e.Delta.Y == 0) return;
            TabScroll.Offset = new Vector(TabScroll.Offset.X - e.Delta.Y * 100, 0);
            e.Handled = true;
        };
    }

    void FitSources()
    {
        double space = SourceHost.Bounds.Width;
        if (space <= 0) return;
        double total = 0, active = 0;
        foreach (var (key, button) in _sourceButtons)
        {
            button.IsVisible = true;
            button.Measure(Size.Infinity);
            total += button.DesiredSize.Width;
            if (key == SourceKey) active = button.DesiredSize.Width;
        }
        MoreSources.IsVisible = total > space;
        if (!MoreSources.IsVisible) return;
        MoreSources.Measure(Size.Infinity);
        space -= MoreSources.DesiredSize.Width + active;
        foreach (var (key, button) in _sourceButtons)
        {
            if (key == SourceKey) continue;
            space -= button.DesiredSize.Width;
            button.IsVisible = space >= 0;
        }
    }

    static bool HasDrives(string key) => key is "local" or "base" or "home" or "laptop" or "work" or "dad";

    void OpenRoot(string key)
    {
        if (Sources.All.TryGetValue(key, out var source))
        {
            Open(key, source.Root);
        }
        FocusList();
    }

    MenuFlyout SourceActions(string key)
    {
        var menu = new MenuFlyout();
        var root = new MenuItem { Header = Lang.T(HasDrives(key) ? "Диски" : "Корень") };
        root.Click += (_, _) => OpenRoot(key);
        menu.Items.Add(root);
        if (Targets.Read().FirstOrDefault(t => t.Key == key) is { } target)
        {
            var terminal = new MenuItem { Header = Lang.T("Терминал"), Icon = Hairline.Sign("terminal") };
            terminal.Click += (_, _) => MachineTerminalAsked?.Invoke(target);
            menu.Items.Add(terminal);
        }
        return menu;
    }

    void LeaveTab()
    {
        _reading?.Cancel();
        _pathRequest?.Cancel();
        if (_locations.TryGetValue(SourceKey, out var group))
        {
            var tab = group.Active;
            if (tab.State == ReadState.Ready && List.SelectedItem is FileRow row) tab.Cursor = row.Name;
            // Do not remember an unfinished navigation as the last good location.
            if (tab.State is ReadState.Loading or ReadState.Cancelled)
            {
                tab.Rollback();
                if (tab.LastRead is { } last) tab.Path = last;
            }
            if (tab.State is ReadState.Loading or ReadState.Cancelled or ReadState.Ready)
            {
                tab.State = ReadState.Unknown;
                tab.Detail = "";
            }
        }
        _shownKey = _foundTitle = "";
    }

    void RestoreTab()
    {
        Path = Group.Active.Path;
        MarkSource();
        Moved?.Invoke(this);
        var tab = Group.Active;
        if (tab.ConfirmTarget || tab.Target is { } old && (old.Source != Sources.Capture(SourceKey)?.Source || old.Data != DataRoot.Path_))
        {
            RejectTarget();
            return;
        }
        Reload(tab.Cursor);
    }

    public void Open(string key, string? path = null)
    {
        if (!Sources.All.ContainsKey(key)) return;
        if (path != null) { Go(key, path, null); return; }
        LeaveTab();
        SourceKey = key;
        RestoreTab();
    }

    public void ResetLocations()
    {
        LeaveTab();
        _locations.Clear();
        SourceKey = "local";
        Path = "";
        Show([], null);
        FolderTabs.Children.Clear();
        TabError.IsVisible = false;
    }

    public void SwapLocations(FilePanel other)
    {
        LeaveTab();
        other.LeaveTab();
        (_locations, other._locations) = (other._locations, _locations);
        (SourceKey, other.SourceKey) = (other.SourceKey, SourceKey);
        RestoreTab();
        other.RestoreTab();
    }

    void AddFolderTab(string path)
    {
        var group = Group;
        var source = group.Active;
        var duplicate = CanUseListing && !ShowingFound && path == source.Path;
        LeaveTab();
        var added = new FolderTab(path);
        if (duplicate)
        {
            // Ctrl+T can be followed by a jump before the duplicate has finished reading.
            // Keep the known starting place, never its rows or permission to operate.
            added.LastRead = path;
            added.Cursor = source.Cursor;
            added.Target = source.Target;
        }
        group.Tabs.Insert(++group.Index, added);
    }

    public void NewFolderTab()
    {
        AddFolderTab(Path);
        RestoreTab();
        FocusList();
    }

    void SelectTab(FolderTab tab)
    {
        int at = Group.Tabs.IndexOf(tab);
        if (at < 0) return;
        if (at != Group.Index)
        {
            LeaveTab();
            Group.Index = at;
            RestoreTab();
        }
        FocusList();
    }

    public void CycleFolderTab(int step)
    {
        var group = Group;
        SelectTab(group.Tabs[(group.Index + step + group.Tabs.Count) % group.Tabs.Count]);
    }

    public void CloseFolderTab() => CloseTab(Group.Active);

    void CloseTab(FolderTab tab)
    {
        var group = Group;
        int at = group.Tabs.IndexOf(tab);
        if (at < 0 || group.Tabs.Count == 1) return;
        bool active = at == group.Index;
        if (active) LeaveTab();
        group.Tabs.RemoveAt(at);
        if (at < group.Index || group.Index == group.Tabs.Count) group.Index--;
        if (active) RestoreTab();
        else RenderTabs();
        FocusList();
    }

    void TabState(ReadState state, string detail = "")
    {
        var tab = Group.Active;
        if (state is ReadState.Ready or ReadState.Failed or ReadState.Unknown) tab.Commit();
        if (state == ReadState.Ready)
        {
            if (tab.LastRead != Path) tab.Cursor = null;
            tab.LastRead = Path;
        }
        tab.Path = Path;
        tab.State = state;
        tab.Detail = detail;
        RenderTabs();
    }

    void RenderTabs()
    {
        var group = Group;
        FolderTabs.Children.Clear();
        TabError.IsVisible = group.Active.State == ReadState.Failed;
        if (TabError.IsVisible)
        {
            TabProblem.Text = group.Active.Detail;
            ToolTip.SetTip(TabProblem, TabProblem.Text);
            RootTab.IsEnabled = Sources.All.ContainsKey(SourceKey);
            RootTab.Content = Lang.T(HasDrives(SourceKey) ? "К дискам" : "К корню");
        }
        foreach (var tab in group.Tabs)
        {
            var active = tab == group.Active;
            var name = tab.Path.TrimEnd('/', '\\').Split('/', '\\').Last();
            if (name.Length == 0) name = Lang.T(HasDrives(SourceKey) ? "Диски" : "Корень");
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            var status = tab.State switch
            {
                ReadState.Ready => Lang.T("Папка прочитана"),
                ReadState.Failed => tab.Detail,
                ReadState.Loading => Lang.T("Чтение папки · Esc для отмены"),
                ReadState.Cancelled => tab.Detail,
                _ => Lang.T("Нет проверки")
            };
            if (tab.State is ReadState.Unknown or ReadState.Cancelled)
                line.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, Margin = new Thickness(2, 0, 3, 0),
                    VerticalAlignment = VerticalAlignment.Center, Stroke = Brushes.Gray, StrokeThickness = 1.5 });
            else
            {
                var sign = Hairline.Sign(tab.State switch { ReadState.Ready => "check", ReadState.Failed => "alert", _ => "refresh" });
                sign.Width = sign.Height = 12;
                sign.VerticalAlignment = VerticalAlignment.Center;
                if (tab.State == ReadState.Ready) sign.Stroke = Brush.Parse("#39AD7A");
                if (tab.State == ReadState.Failed) sign.Stroke = Brush.Parse("#EB9443");
                if (tab.State == ReadState.Loading)
                {
                    var spinner = new Border { Child = sign, RenderTransform = new RotateTransform() };
                    spinner.Classes.Add("reading");
                    line.Children.Add(spinner);
                }
                else line.Children.Add(sign);
            }
            line.Children.Add(TabLabel(name));
            var button = new ToggleButton { Classes = { "switch" }, Content = line, IsChecked = active, Height = 23, MinHeight = 23,
                Padding = new Thickness(7, 0), Margin = new Thickness(0, 0, 3, 0) };
            var route = Sources.RouteInfo(SourceKey);
            ToolTip.SetTip(button, (tab.Path.Length > 0 ? tab.Path : name) + "\n" + status
                + (route.Length > 0 ? "\n" + route : ""));
            Avalonia.Automation.AutomationProperties.SetName(button, name + ", " + status);
            button.Click += (_, _) => { button.IsChecked = true; SelectTab(tab); };
            button.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(button).Properties.IsMiddleButtonPressed) return;
                e.Handled = true;
                CloseTab(tab);
            };
            button.ContextRequested += (_, e) =>
            {
                var menu = new MenuFlyout();
                var close = new MenuItem { Header = Lang.T("Закрыть вкладку"), IsEnabled = group.Tabs.Count > 1 };
                close.Click += (_, _) => CloseTab(tab);
                menu.Items.Add(close);
                foreach (var choice in group.Tabs)
                {
                    var item = new MenuItem { Header = (choice.Path.Length == 0 ? Lang.T(HasDrives(SourceKey) ? "Диски" : "Корень") : choice.Path).Replace("_", "__"),
                        ToggleType = MenuItemToggleType.Radio, IsChecked = choice == group.Active };
                    item.Click += (_, _) => SelectTab(choice);
                    menu.Items.Add(item);
                }
                menu.ShowAt(button);
                e.Handled = true;
            };
            FolderTabs.Children.Add(button);
        }
        RevealTab();
    }

    void RevealTab() => Dispatcher.UIThread.Post(() =>
        FolderTabs.Children.OfType<ToggleButton>().FirstOrDefault(b => b.IsChecked == true)?.BringIntoView(),
        DispatcherPriority.Background);

    static TextBlock TabLabel(string name)
    {
        var label = new TextBlock { Text = name, MaxWidth = 144, ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
        label.SizeChanged += (_, e) =>
        {
            double width = e.NewSize.Width;
            label.OpacityMask = width > 0 && label.TextLayout.WidthIncludingTrailingWhitespace > width
                ? new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(Colors.Black, Math.Max(0, 1 - 26 / width)),
                                      new GradientStop(Colors.Transparent, 1) },
                }
                : null;
        };
        return label;
    }
}
