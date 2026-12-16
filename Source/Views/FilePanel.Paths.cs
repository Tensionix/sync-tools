using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AudionSyncTools.Core;
using Avalonia.Controls;
using Avalonia.Input;

namespace AudionSyncTools.Views;

public partial class FilePanel
{
    CancellationTokenSource? _pathRequest;

    bool _showFullPath = true;

    public void ShowFullPath(bool show)
    {
        _showFullPath = show;
        CrumbScroll.IsVisible = show;
        UpdatePathRow();
        if (show) RevealFolder();
    }

    void RevealFolder() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (_showFullPath) CrumbScroll.Offset = new Avalonia.Vector(Math.Max(0, CrumbScroll.Extent.Width - CrumbScroll.Viewport.Width), 0);
    }, Avalonia.Threading.DispatcherPriority.Background);

    void UpdatePathRow()
    {
        PathRow.IsVisible = _showFullPath || QuickBox.IsVisible;
    }

    void WirePathButtons()
    {
        CrumbScroll.ScrollChanged += (_, e) =>
        {
            if (e.ExtentDelta.X != 0 || e.ViewportDelta.X != 0) RevealFolder();
        };
        QuickBox.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdatePathRow(); };
        PathCopy.Click += async (_, _) =>
        {
            if (!Sources.All.TryGetValue(SourceKey, out var source)) return;
            var text = PanelPath.Copy(source, Path);
            if (text.Length == 0) { PathError(PathCopy, "Папка не выбрана"); return; }
            try
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException();
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
                Hairline.Feedback(PathCopy, true);
            }
            catch { PathError(PathCopy, "Буфер обмена недоступен"); }
        };

        bool ctrl = false;
        PathPaste.AddHandler(PointerPressedEvent, (_, e) => ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control),
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        PathPaste.AddHandler(KeyDownEvent, (_, e) => ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control),
            Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        PathPaste.Click += async (_, _) =>
        {
            bool newTab = ctrl;
            ctrl = false;
            if (!Sources.All.TryGetValue(SourceKey, out var source)) return;
            var binding = Sources.Capture(SourceKey);
            if (binding == null) return;
            _pathRequest?.Cancel();
            using var request = _pathRequest = new CancellationTokenSource();
            bool Current() => !request.IsCancellationRequested && binding.Current && SourceKey == source.Key;
            try
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException();
                var text = await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard);
                if (!Current()) return;
                var target = PanelPath.Parse(source, text);
                if (target is null) { PathError(PathPaste, "Нужен путь к папке или файлу на выбранном источнике"); return; }
                var cancel = request.Token;
                string? select = null;
                if (target != source.Root && await IsFile(source, target, cancel))
                {
                    if (!Current()) return;
                    select = System.IO.Path.GetFileName(target);
                    target = Sources.Parent(source.Key, target);
                }
                if (!Current()) return;
                if (target == null) { PathError(PathPaste, "Путь недоступен"); return; }
                var result = await Listing.Read(binding, target, Palette, cancel);
                if (!Current()) return;
                var comparison = !source.IsRemote || target.Length >= 3 && target[0] == '/' && target[2] == ':'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var match = select == null ? null : result.Rows?.Find(r => !r.IsDir && r.Name.Equals(select, comparison));
                if (result.Rows == null || select != null && match == null)
                {
                    PathError(PathPaste, "Путь недоступен");
                    return;
                }
                if (match != null && QuickOn) CloseQuickFilter();
                // Commit only a successful read. Reuse these exact rows, including for a slow remote.
                _pathRequest = null;
                _foundTitle = "";
                if (newTab) AddFolderTab(target);
                AcceptTarget();
                Path = target;
                Moved?.Invoke(this);
                LoadListing(match?.Name, result);
                FocusList();
                Hairline.Feedback(PathPaste, true);
            }
            catch (OperationCanceledException) { }
            catch { if (Current()) PathError(PathPaste, "Путь недоступен"); }
            finally { if (ReferenceEquals(_pathRequest, request)) _pathRequest = null; }
        };
        DetachedFromVisualTree += (_, _) => _pathRequest?.Cancel();
    }

    static async Task<bool> IsFile(Source source, string target, CancellationToken cancel)
    {
        if (!source.IsRemote) return await Task.Run(() => System.IO.File.Exists(target), cancel);
        if (target.EndsWith('/')) return false;
        var answer = await Rclone.Run(new[] { "lsjson", "--stat", Sources.RemotePath(source.Key, target) }, 30, cancel);
        if (answer.Code != 0) throw new InvalidOperationException();
        using var entry = JsonDocument.Parse(answer.Output);
        return !entry.RootElement.GetProperty("IsDir").GetBoolean();
    }

    void PathError(Button button, string reason)
    {
        Hairline.Feedback(button, false);
        Status.Text = Lang.T(reason);
    }
}
