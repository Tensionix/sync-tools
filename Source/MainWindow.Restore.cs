using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using AudionSyncTools.Core;
using AudionSyncTools.Views;

namespace AudionSyncTools;

public partial class MainWindow
{
    sealed record RouteResult(string Route, string SSH, string SFTP);
    sealed record RecoveryReport(string? Stage, bool SshdSkipped, string? Issue, RouteResult[]? Routes);

    bool _restoring;
    bool _userRestore;
    int? _restoreExit;
    RecoveryReport? _restoreReport;
    bool _checking;
    bool _routeChecked;
    RecoveryReport? _routeReport;

    bool RecoveryBusy => _restoring || _checking || _jobs.Running;
    static bool RestoreDataSelected => DataRoot.Pointed && DataRoot.Chosen;

    bool CanStartRecovery()
    {
        if (!RestoreDataSelected)
        {
            Journal.Add(Lang.T("[окно] папка данных не выбрана: SETUP → ПАПКА ДАННЫХ"));
            return false;
        }
        if (!RecoveryBusy) return true;
        Journal.Add(Lang.T("[окно] дождись завершения текущей операции"));
        return false;
    }

    static string? NewRecoveryReportPath()
    {
        try { return Path.Combine(Paths.State, $"restore-{Guid.NewGuid():N}.json"); }
        catch
        {
            Journal.Add(Lang.T("[окно] не удалось подготовить файл результата RESTORE"));
            return null;
        }
    }

    static RecoveryReport? ReadRecoveryResult(string path)
    {
        try { return JsonSerializer.Deserialize<RecoveryReport>(File.ReadAllText(path)); }
        catch { return null; }
    }

    async Task<(int ExitCode, RecoveryReport? Report)> RunRecoveryConsole(string operation, string mode = "restore")
    {
        using var pending = Pending();
        if (NewRecoveryReportPath() is not { } report) return (-1, null);
        var done = report + ".done";
        try
        {
            using var console = Scripts.StartConsole(Path.Combine("Engine", "Scripts", "Invoke-RecoveryConsole.ps1"),
                new[] { "-Operation", operation, "-Mode", mode, "-Root", DataRoot.Path_, "-ResultPath", report });
            if (console is null) return (-1, null);
            // The console remains open for reading. The worker's exit is published before its prompt.
            while (!File.Exists(done) && !console.HasExited) await Task.Delay(150);
            if (File.Exists(done) && int.TryParse(File.ReadAllText(done), out int code))
                return (code, ReadRecoveryResult(report));
            return (-1, null);
        }
        catch (Exception ex)
        {
            Journal.Add(Lang.F("[окно] RESTORE: {0}", ex.Message));
            return (-1, null);
        }
        finally
        {
            foreach (var file in new[] { report, done, done + ".tmp" })
                try { File.Delete(file); } catch { }
        }
    }

    async Task RestoreMachine()
    {
        using var pending = Pending();
        if (!CanStartRecovery()) return;
        var choice = await ChoiceDialog.Ask(this, "RESTORE", new[]
        {
            new Choice("restore", "Восстановить эту машину", "Сохранить SSH config и настроить SSHD. Может потребоваться UAC."),
            new Choice("user", "Без UAC · только профиль", "Сохранить SSH config, оставить службу SSHD без изменений и проверить SSH/SFTP."),
            new Choice("routes", "Восстановить и заменить SSH config", "Маршруты из DATA; прежний config сохранить одной копией"),
            new Choice("mirror", "Начисто из DATA (MIRROR)", "После переустановки: C: ровно как в DATA, лишнее - в DATA\\Recovery. Ждёт UAC, вход в Access и пароли роутеров"),
        });
        if (choice is null || !CanStartRecovery()) return;
        ClearRecoveryResult();
        _userRestore = choice == "user";
        _restoring = true;
        PaintRecoveryResult();
        try
        {
            (_restoreExit, _restoreReport) = await RunRecoveryConsole("Restore", choice);
            if (_restoreExit is 0 or 2 || _restoreReport?.Stage == "probe")
            {
                _routeChecked = true;
                _routeReport = _restoreReport;
            }
        }
        finally
        {
            _restoring = false;
            PaintRecoveryResult();
            Journal.Add(DescribeRestore());
            RefreshState();
        }
    }

    async Task CheckRestoredRoutes()
    {
        using var pending = Pending();
        if (!CanStartRecovery()) return;
        _routeChecked = true;
        _checking = true;
        _routeReport = null;
        PaintRecoveryResult();
        try
        {
            var (code, report) = await RunRecoveryConsole("Check");
            _routeReport = code is 0 or 2 || report is { Routes: null } ? report : null;
        }
        finally
        {
            _checking = false;
            PaintRecoveryResult();
            Journal.Add(DescribeRoutes());
        }
    }

    void ClearRecoveryResult()
    {
        _restoreExit = null;
        _restoreReport = null;
        _routeChecked = false;
        _routeReport = null;
    }

    void UpdateRecoveryButtons()
    {
        bool busy = RecoveryBusy;
        if (_barButtons.TryGetValue("SetupDataFolderButton", out var data))
        {
            data.IsEnabled = !busy;
            if (data.Content is StackPanel { Children.Count: > 1 } stack && stack.Children[1] is TextBlock hint)
            {
                hint.MaxWidth = 160;
                hint.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
                hint.Text = RestoreDataSelected ? DataRoot.Profile : Lang.T("не выбрана");
            }
            if (RestoreDataSelected) ToolTip.SetTip(data, DataRoot.Path_);
        }
        bool ready = !busy && RestoreDataSelected;
        if (_barButtons.TryGetValue("SetupRestoreButton", out var restore)) restore.IsEnabled = ready;
        if (_barButtons.TryGetValue("SetupRouteCheckButton", out var check)) check.IsEnabled = ready;
    }

    void PaintRecoveryResult()
    {
        UpdateRecoveryButtons();
        var summary = string.Join(" · ", new[] { DescribeRestore(), DescribeRoutes() }.Where(text => text.Length > 0));
        RecoverySummaryText.Text = summary;
        ToolTip.SetTip(RecoverySummaryText, summary);
        RecoveryResult.IsVisible = _section == "setup" && summary.Length > 0;
    }

    string DescribeRestore() => _restoring ? Lang.T("RESTORE выполняется…") : _restoreExit switch
    {
        null => "",
        0 or 2 when _userRestore && _restoreReport?.SshdSkipped == true => Lang.T("Профиль восстановлен. SSHD без изменений."),
        0 or 2 when _restoreReport?.SshdSkipped == true => Lang.T("SSHD пропущен. Запусти SSHD с правами администратора."),
        0 or 2 => Lang.T("Локальные шаги RESTORE завершены."),
        _ => RestoreStage(_restoreReport?.Stage) is { } stage
            ? Lang.F("RESTORE остановилось на шаге {0}.", stage) : Lang.T("RESTORE не завершилось."),
    };

    string DescribeRoutes()
    {
        if (!_routeChecked) return "";
        if (_checking) return Lang.T("Проверка SSH/SFTP выполняется…");
        if (_routeReport?.Routes is not { } routes)
            return _routeReport?.Issue switch
            {
                "trust" => Lang.T("Проверка не запустилась. Нужны SSH config и known_hosts из DATA."),
                "rclone" => Lang.T("Проверка SFTP требует rclone. Открой SETTINGS → ОБНОВИТЬ."),
                _ => Lang.T("Проверка SSH/SFTP не завершилась."),
            };
        if (routes.Length == 0) return Lang.T("Маршруты для проверки SSH/SFTP не найдены.");
        var failed = routes.Where(row => row.SSH != "OK" || row.SFTP != "OK").Select(row => row.Route).ToArray();
        var summary = Lang.F("SSH/SFTP {0} из {1}", routes.Length - failed.Length, routes.Length);
        return failed.Length == 0 ? summary : summary + " · " + Lang.F("ошибки на {0}", string.Join(", ", failed));
    }

    static string? RestoreStage(string? stage) => stage switch
    {
        "prepare" => Lang.T("подготовка"),
        "keys" => "IMPORT KEYS",
        "sshd" => "SSHD",
        "ssh-tun" => "SSH TUN",
        "sign-in" => Lang.T("вход в аккаунт"),
        _ => null,
    };

}
