using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AudionSyncTools.Core;
using AudionSyncTools.Views;

namespace AudionSyncTools;

public partial class MainWindow
{
    DiffWindow? _comparison;
    bool _diffVisible;

    void ClearComparison()
    {
        _comparison?.InvalidateReport();
        if (!_diffVisible) return;
        _diffVisible = false;
        LeftPanel.ShowComparison(null);
        RightPanel.ShowComparison(null);
    }

    async void ComparePanels()
    {
        if (_comparison != null || !Ready(LeftPanel, RightPanel)) return;
        if (new[] { LeftPanel, RightPanel }.Any(p => p.ShowingFound || AtDisks(p) ||
            Sources.Get(p.SourceKey).Probe.Length > 0 && p.Path == "/"))
        {
            Say("Откройте две папки для сравнения.");
            return;
        }
        using var pending = Pending();
        ClearComparison();
        var left = Place.Of(LeftPanel);
        var right = Place.Of(RightPanel);
        bool Current() => LeftPanel.CanUseListing && RightPanel.CanUseListing &&
            Place.Of(LeftPanel) == left && Place.Of(RightPanel) == right;
        var context = new Rclone.Context(null);
        var diff = new PanelDiff(left.Binding.Address(left.Path), right.Binding.Address(right.Path), context);
        void Validate(CancellationToken token)
        {
            left.ValidateRead(token, context);
            right.ValidateRead(token, context);
        }
        async Task<DiffRow[]> Run(bool contents, CancellationToken token)
        {
            if (!Current()) throw new InvalidDataException(Lang.T("Источник или маршрут изменился. Повторите операцию."));
            var rows = await Task.Run(async () =>
            {
                Validate(token);
                var result = await diff.Compare(contents, token);
                Validate(token);
                return result;
            }, token);
            token.ThrowIfCancellationRequested();
            if (!Current()) throw new InvalidDataException(Lang.T("Источник или маршрут изменился. Повторите операцию."));
            return rows;
        }
        var view = _comparison = new DiffWindow { Icon = Icon, Run = Run };
        view.SetPaths(Where(LeftPanel), Where(RightPanel));
        try { await view.ShowDialog(this); }
        finally { _comparison = null; }
        if (view.Report == null || !Current()) return;
        var badges = view.Report.Where(row => !row.Path.Contains('/')).ToDictionary(row => row.Path, StringComparer.Ordinal);
        _diffVisible = true;
        LeftPanel.ShowComparison(badges);
        RightPanel.ShowComparison(badges);
        _active.FocusList();
    }
}
