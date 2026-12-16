using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using AudionSyncTools.Core;

namespace AudionSyncTools.Views;

public partial class DiffWindow : Window
{
    readonly CancellationTokenSource _stop = new();
    public DiffRow[]? Report { get; private set; }
    public Func<bool, CancellationToken, Task<DiffRow[]>> Run { get; init; } = null!;

    public DiffWindow()
    {
        InitializeComponent();
        Title = Lang.T("Сравнение папок");
        HideEqual.Content = Lang.T("Скрыть совпадения");
        Verify.Content = Lang.T("СВЕРИТЬ БАЙТЫ");
        var headers = new[] { "Результат", "Относительный путь", "Слева", "Справа" };
        for (int i = 0; i < headers.Length; i++) Results.Columns[i].Header = Lang.T(headers[i]);
        HideEqual.IsCheckedChanged += (_, _) => Display();
        Results.SelectionChanged += (_, _) =>
        {
            Detail.Text = Results.SelectedItem is DiffRow row
                ? row.Detail + (row.Times.Length > 0 ? "\n" + row.Times : "") : "";
        };
        Done.Click += (_, _) => Close();
        Closed += (_, _) => _stop.Cancel();
        Opened += async (_, _) => await Load(false);
        Verify.Click += async (_, _) => await Load(true);
    }

    public void InvalidateReport()
    {
        Report = null;
        Close();
    }

    public void SetPaths(string left, string right)
    {
        ToolTip.SetTip(LeftPath, LeftPath.Text = left);
        ToolTip.SetTip(RightPath, RightPath.Text = right);
    }

    void Display()
    {
        if (Report == null) return;
        var rows = HideEqual.IsChecked == true ? Report.Where(r => !r.Equal).ToArray() : Report;
        Results.ItemsSource = rows;
        Detail.Text = rows.Length == 0 ? Lang.T("Нет строк для показа") : "";
        if (rows.Length > 0) Results.SelectedIndex = 0;
    }

    async Task Load(bool contents)
    {
        Verify.IsEnabled = HideEqual.IsEnabled = false;
        Done.Content = Lang.T("ОТМЕНА");
        Summary.Text = Lang.T(contents ? "Сверяю содержимое…" : "Сравниваю папки…");
        Hint.Text = Lang.T("Esc — остановить сравнение");
        Detail.Text = "";
        Results.ItemsSource = null;
        Report = null;
        try
        {
            var rows = await Run(contents, _stop.Token);
            if (_stop.IsCancellationRequested) return;
            Report = rows;
            int different = rows.Count(r => r.IsLeft || r.IsRight || r.Differs);
            Summary.Text = Lang.F("Путей {0} · различий {1} · не проверено {2} · ошибок {3}",
                rows.Length, different, rows.Count(r => r.Unchecked), rows.Count(r => r.Failed));
            Hint.Text = Lang.T(contents ? "Проверка содержимого завершена." : "Все подпапки. Сверка байтов читает файлы, в том числе по сети.");
            Display();
            Verify.IsEnabled = !contents && rows.Any(r => r.Left?.Folder == false && r.Right?.Folder == false);
            HideEqual.IsEnabled = true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Summary.Text = Lang.T("Ошибка сравнения");
            Hint.Text = ex is InvalidDataException ? ex.Message : Lang.T("Не удалось прочитать обе папки полностью.");
        }
        Done.Content = Lang.T("ЗАКРЫТЬ");
    }
}
