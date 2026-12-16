using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Avalonia.Controls;
using AudionSyncTools.Core;
using AudionSyncTools.Views;

namespace AudionSyncTools;

/// <summary>
/// Ctrl+F and Alt+F7: the search window (Views\SearchWindow.cs). One window for the program: asked
/// for again, it comes to the front and takes the place of the active panel. From its table the
/// active panel goes to the folder of a found file and stands on it.
/// </summary>
public partial class MainWindow
{
    SearchWindow? _search;
    CancellationTokenSource? _walk;

    // Ctrl+B is the unfiltered search, committed to the starting panel only
    // when the tree has been read. No temporary tab or background refresh.
    async void ToggleFlat()
    {
        if (_walk != null) { _walk.Cancel(); return; }
        var panel = _active;
        if (panel.ShowingFound) { panel.LeaveFound(); return; }
        if (!Ready(panel)) return;
        if (AtDisks(panel) || Sources.Get(panel.SourceKey).Probe.Length > 0 && panel.Path == "/")
        {
            Say("Откройте папку для плоского просмотра.");
            return;
        }

        using var pending = Pending();
        using var run = _walk = new CancellationTokenSource();
        var place = Place.Of(panel);
        var files = new List<Found>();
        SearchProgress? final = null;
        void Progress(SearchProgress update)
        {
            if (update.Done) { final = update; return; }
            Dispatcher.UIThread.Post(() =>
            {
                if (run == _walk && !run.IsCancellationRequested)
                    panel.ShowWalk(Lang.F("Читаю подпапки · файлов {0} · Esc — отменить", update.Found));
            });
        }
        panel.ListingInvalidated += run.Cancel;
        panel.ShowWalk(Lang.F("Читаю подпапки · файлов {0} · Esc — отменить", 0));
        try
        {
            var context = new Rclone.Context(null);
            await Task.Run(async () =>
            {
                place.ValidateRead(run.Token, context);
                await SearchRun.Run(place.Binding.Address(place.Path), new SearchQuery(), files.AddRange, Progress, run.Token, context);
                place.ValidateRead(run.Token, context);
            }, run.Token);
            if (run.IsCancellationRequested || panel != _active || !panel.CanUseListing ||
                !place.Binding.Current || Place.Of(panel) != place) return;
            if (final == null || final.Trouble.Length > 0)
            {
                Say("Не удалось прочитать список файлов целиком.");
                return;
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!run.IsCancellationRequested)
                Say(ex is InvalidDataException ? ex.Message : "Не удалось прочитать список файлов целиком.");
            return;
        }
        finally
        {
            panel.ListingInvalidated -= run.Cancel;
            _walk = null;
            panel.ShowWalk("");
        }
        string title = final.Cut ? Lang.F("Первые {0} файлов · Esc — назад", SearchRun.Limit)
            : Lang.T("Все файлы · Ctrl+B — назад");
        panel.ShowFound(place.Key, place.Path, title, files, place.Folder, place.Drive, flat: true);
    }

    void OpenSearch()
    {
        if (_search is null)
        {
            _search = new SearchWindow(Icon, _settings) { Place = () => (_active.SourceKey, _active.Path) };
            _search.GoTo += ShowFound;
            _search.Feed += (key, path, title, files, folder, drive) =>
            {
                if (_settingsOpen) ToggleSettings(false);
                _active.ShowFound(key, path, title, files, folder, drive);
                Activate();
                _active.FocusList();
            };
            _search.Closed += (_, _) => _search = null;
            // A window of its own, not one held above the main: the panel it sends to a file must not hide behind it.
            _search.Show();
        }
        else
        {
            if (_search.WindowState == WindowState.Minimized) _search.WindowState = WindowState.Normal;
            _search.Activate();
        }
        _search.FollowPanel();
    }

    /// <summary>ПЕРЕЙТИ К ФАЙЛУ: the active panel opens the folder of the file - whatever it showed before - and stands on the file.</summary>
    void ShowFound(string key, string root, Found file)
    {
        var folder = root;
        foreach (var step in file.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries)) folder = Sources.Child(folder, step);
        if (_settingsOpen) ToggleSettings(false);
        _active.Go(key, folder, file.Name);
        Activate();
        _active.FocusList();
    }
}
