using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AudionSyncTools.Core;
using AudionSyncTools.Views;

namespace AudionSyncTools;

public partial class MainWindow
{
    async Task GateBoard()
    {
        using var pending = Pending();
        if (!NeedData()) return;
        var root = DataRoot.Path_;
        var body = new Grid { Margin = new Thickness(18), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto,Auto"), RowSpacing = 9 };
        var dialog = new Window
        {
            Title = "Base Gate", Width = 716, Height = 444, MinWidth = 680, MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Content = body
        };
        dialog[!TemplatedControl.BackgroundProperty] = new DynamicResourceExtension("AppBg");
        dialog[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension("TextMain");
        dialog[!TemplatedControl.FontFamilyProperty] = new DynamicResourceExtension("FontUi");
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var message = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12 };
        var observation = new TextBlock { FontSize = 12 };
        var isolation = new TextBlock { FontSize = 12 };
        var list = new ListBox();
        var handshakes = new List<(TextBlock Cell, long Seconds)>();
        DateTimeOffset? checkedAt = null;
        bool failed = false, highlighted = false;
        int unknown = 0, differences = 0;
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => UpdateAge();
        dialog.Closed += (_, _) => clock.Stop();
        var devices = new List<JsonElement>();
        bool busy = false, configured = false;
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };

        void UpdateAge()
        {
            long elapsed = checkedAt is { } time ? Math.Max(0, (long)(DateTimeOffset.UtcNow - time).TotalSeconds) : 0;
            bool stale = failed || elapsed >= 180;
            string summary = checkedAt == null
                ? Lang.T("Локальный реестр · роутер не проверен")
                : Lang.F("Сверка {0} с назад · расхождений {1} · неизвестных устройств {2}", elapsed, differences, unknown);
            observation.Text = stale && checkedAt != null ? Lang.T("Устарело") + " · " + summary : summary;
            bool warn = stale || differences + unknown > 0;
            if (highlighted != warn)
            {
                highlighted = warn;
                observation[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(warn ? "AmberInk" : "TextMain");
            }
            foreach (var (cell, seconds) in handshakes)
                cell.Text = stale ? "—" : (seconds + elapsed) + Lang.T(" с назад");
        }

        Grid Row(string name, string status, string router, string age)
        {
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("185,140,165,110"), Margin = new Thickness(7,3) };
            int col = 0;
            foreach (var value in new[] { name, status, router, age })
            {
                var cell = new TextBlock { Text = value, FontSize = 12, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
                Grid.SetColumn(cell, col++);
                line.Children.Add(cell);
            }
            return line;
        }
        var header = Row(Lang.T("Устройство"), Lang.T("Реестр"), Lang.T("Роутер"), Lang.T("Рукопожатие"));
        foreach (var part in new Control[] { toolbar, observation, isolation, header, list, actions, message })
        {
            Grid.SetRow(part, body.Children.Count);
            body.Children.Add(part);
        }

        void ShowRoster(JsonElement data)
        {
            configured = Flag(data,"configured");
            checkedAt = DateTimeOffset.TryParse(Text(data,"checkedAt"), out var stamp) ? stamp : null;
            unknown = data.TryGetProperty("unknownCount", out var count) ? count.GetInt32() : 0;
            isolation.Text = DateTimeOffset.TryParse(Text(data,"isolationVerifiedAt"), out var manual)
                ? Lang.F("Изоляция · отметка владельца от {0}", manual.ToLocalTime().ToString("dd.MM.yyyy HH:mm"))
                : Lang.T("Изоляция · дата ручной проверки неизвестна");
            failed = false;
            differences = 0;
            handshakes.Clear();
            list.Items.Clear();
            devices.Clear();
            foreach (var device in data.GetProperty("devices").EnumerateArray())
            {
                string state = Text(device, "registered");
                if (state.Length == 0) state = Text(device, "state");
                bool mismatch = Text(device, "state") == "Mismatch";
                if (state == "Revoked" && !mismatch) continue;
                devices.Add(device.Clone());
                var row = Row(Text(device,"name"), state switch {
                    "Active" => Lang.T("Разрешено"), "Paused" => Lang.T("Пауза"),
                    "Revoked" => Lang.T("Отозвано"), "Pending" => Lang.T("Не завершено"),
                    _ => Lang.T("Проверить") }, Text(device,"observed") switch {
                    "Present" => Lang.T("Есть в настройках"), "Absent" => Lang.T("Нет записи"),
                    "Missing" => Lang.T("Запись пропала"), "Unexpected" => Lang.T("Запись осталась"),
                    "Address" => Lang.T("Адрес не совпал"), "RuntimeOnly" => Lang.T("Только в интерфейсе"),
                    _ => "—" }, "—");
                if (mismatch || state == "Pending")
                {
                    differences++;
                    row.Children[2][!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AmberInk");
                }
                if (checkedAt != null && device.GetProperty("age") is { ValueKind: JsonValueKind.Number } number)
                    handshakes.Add(((TextBlock)row.Children[3], number.GetInt64()));
                list.Items.Add(row);
            }
            UpdateAge();
            if (checkedAt != null) clock.Start(); else clock.Stop();
        }

        async Task Invoke(string op, params string[] args)
        {
            if (busy || root != DataRoot.Path_) return;
            busy = true;
            bool mutation = op is "Add" or "Pause" or "Resume" or "Revoke" or "Configure" or "Rename";
            bool reload = false;
            toolbar.IsEnabled = actions.IsEnabled = list.IsEnabled = false;
            message.Text = Lang.T("Подожди немного…");
            try
            {
                var command = new[] { "-Root", root, "-Action", op }.Concat(args).ToArray();
                var (_, output) = await Task.Run(() => Scripts.Capture(SetupScript("Base-Gate.ps1"), command, false));
                using var doc = JsonDocument.Parse(output.Trim());
                var data = doc.RootElement;
                if (!Flag(data,"ok"))
                {
                    reload = mutation;
                    if (op is "Refresh" or "Reply") { failed = true; UpdateAge(); }
                    message.Text = Text(data,"error") switch
                    {
                        "settings" => Lang.T("Нужен проверенный отдельный шлюз /24. Сначала отзови прежние разрешения."),
                        "changed" => Lang.T("Параметры шлюза изменились. Проверь интерфейс, сеть, ключ и порт."),
                        "uncertain" when op == "Revoke" => Lang.T("Отзыв не подтверждён. Проверь роутер и повтори сверку."),
                        "router" => Lang.T("Проверь ROUTER PASS, адрес и отдельный интерфейс WireGuard."),
                        "request" => Lang.T("Заявка повреждена, изменилась или уже использована."),
                        "name" => Lang.T("Выбери уникальное имя длиной до 32 символов."),
                        "uncertain" or "write" => Lang.T("Запись не подтверждена. Обнови список и проверь роутер."),
                        "conflict" => Lang.T("Проверь адреса и состояние устройств на шлюзе."),
                        _ => Lang.T("Проверь папку данных, выбор устройства и файл назначения.")
                    };
                    return;
                }
                if (op == "Client") { message.Text = Lang.T("Клиент сохранён без профиля и ключей."); return; }
                if (op == "Inspect")
                {
                    var code = Text(data,"code");
                    var answer = await FormDialog.Ask(dialog, "Base Gate", Lang.T("РАЗРЕШИТЬ"),
                        new[] { Lang.T("Сверь код заявки с отправителем по телефону."), code,
                            Lang.T("Только интернет. Без срока. Доступ можно отозвать.") },
                        fields: new[] { new FormField("name", Lang.T("Имя устройства"), Text(data,"name")) });
                    message.Text = "";
                    if (answer == null) return;
                    var name = answer.Fields["name"].Trim();
                    if (name.Length == 0 || name.StartsWith('-')) return;
                    busy = false;
                    await Invoke("Add", "-File", args[1], "-Code", code, "-Name", name);
                    return;
                }
                ShowRoster(data);
                message.Text = !configured ? Lang.T("Сначала настрой отдельный шлюз и проверь изоляцию от домашней сети.")
                    : checkedAt == null ? Lang.T("Нажми СВЕРИТЬ для проверки роутера без изменения доступа.")
                    : differences + unknown > 0 ? Lang.T("Проверь расхождения на шлюзе. Неизвестные устройства не удаляются.")
                    : Lang.T("Реестр совпадает с ответом роутера. Рукопожатие не подтверждает изоляцию.");
                if (Text(data, "reply") is { Length: > 0 } file)
                {
                    message.Text = Lang.T("Сверь код ответа с получателем") + "   " + Text(data,"code");
                    var target = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                        { Title = "Base Gate", SuggestedFileName = "BaseGate.gate", DefaultExtension = "gate" });
                    if (target?.TryGetLocalPath() is { } path && !File.Exists(path)) File.Copy(file, path);
                    else message.Text += "   ·   " + Lang.T("Повторить через ОТВЕТ");
                }
            }
            catch
            {
                reload = mutation;
                if (op is "Refresh" or "Reply") { failed = true; UpdateAge(); }
                message.Text = Lang.T("Нет подтверждения операции. Нажми СВЕРИТЬ для проверки.");
            }
            finally
            {
                busy = false;
                toolbar.IsEnabled = actions.IsEnabled = list.IsEnabled = true;
                if (reload)
                {
                    // A failed write may have persisted Pending. Read DATA only, never retry the command.
                    var warning = message.Text;
                    failed = true;
                    UpdateAge();
                    await Invoke("List");
                    message.Text = warning;
                }
            }
        }

        Button Add(StackPanel panel, string label, Func<Task> click)
        {
            var b = new Button { Content = label, MinHeight = 30, Padding = new Thickness(10,4) };
            b.Click += async (_, _) => { try { await click(); } catch { message.Text = Lang.T("Операция прервана."); } };
            panel.Children.Add(b);
            return b;
        }

        Add(toolbar, Lang.T("+ ЗАЯВКА"), async () =>
        {
            if (!configured) { message.Text = Lang.T("Сначала настрой отдельный шлюз и проверь изоляцию от домашней сети."); return; }
            var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = "Base Gate", AllowMultiple = false, FileTypeFilter = new[] { new FilePickerFileType("Base Gate") { Patterns = new[] { "*.gatereq" } } } });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await Invoke("Inspect", "-File", path);
        }).Classes.Add("run");
        Add(toolbar, Lang.T("СВЕРИТЬ"), () => Invoke("Refresh"));
        Add(toolbar, Lang.T("СОХРАНИТЬ КЛИЕНТ"), async () =>
        {
            var target = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Base Gate", SuggestedFileName = "AudionBaseGate.exe" });
            if (target?.TryGetLocalPath() is { } file) await Invoke("Client", "-File", file);
        });
        Add(toolbar, Lang.T("НАСТРОЙКИ ШЛЮЗА"), async () =>
        {
            var form = await FormDialog.Ask(dialog, "Base Gate", Lang.T("ПРОВЕРИТЬ"),
                new[] { Lang.T("Отдельный пустой интерфейс WireGuard на router-base. Нужна маска /24.") },
                fields: new[] { new FormField("Interface", "WireguardN"), new FormField("Gateway", Lang.T("Адрес шлюза в отдельной сети (.1)")),
                    new FormField("Endpoint", Lang.T("Внешнее имя без порта")), new FormField("Dns","DNS IPv4"),
                    new FormField("Updates", Lang.T("HTTPS JSON для обновлений (необязательно)")) });
            if (form == null || form.Fields.Values.Any(s => s.Trim().StartsWith('-'))) return;
            if (await FormDialog.Ask(dialog, "Base Gate", Lang.T("ПОДТВЕРЖДАЮ"),
                new[] { Lang.T("Ты проверил правила роутера с тестового устройства?"),
                    Lang.T("Доступен только интернет. Закрыты LAN, роутер и другие клиенты, включая IPv6."),
                    Lang.T("Программа не создаёт и не проверяет правила изоляции автоматически.") }) == null) return;
            await Invoke("Configure", form.Fields.Where(kv => kv.Value.Trim().Length != 0)
                .SelectMany(kv => new[] { "-" + kv.Key, kv.Value.Trim() }).Append("-IsolationVerified").ToArray());
        });
        foreach (var (key, caption) in new[] { ("Rename", Lang.T("ИМЯ")), ("Reply", Lang.T("ОТВЕТ")), ("Pause", Lang.T("ПАУЗА")),
            ("Resume", Lang.T("ВОЗОБНОВИТЬ")), ("Revoke", Lang.T("ОТОЗВАТЬ")) })
        {
            Add(actions, caption, async () =>
            {
                if (list.SelectedIndex < 0) { message.Text = Lang.T("Выбери устройство."); return; }
                var item = devices[list.SelectedIndex];
                if (Text(item,"registered") == "Revoked")
                {
                    message.Text = Lang.T("Запись уже отозвана. Проверь её на роутере вручную.");
                    return;
                }
                string name = Text(item, "name"), id = Text(item,"id");
                if (key == "Rename")
                {
                    var form = await FormDialog.Ask(dialog, "Base Gate", caption, fields: new[] { new FormField("name", Lang.T("Имя устройства"), name) });
                    if (form?.Fields["name"].Trim() is { Length: > 0 } value && !value.StartsWith('-')) await Invoke(key, "-Id", id, "-Name", value);
                    return;
                }
                if (key == "Reply" || await FormDialog.Ask(dialog, "Base Gate", caption, new[] { name, caption + "?" }) != null)
                    await Invoke(key, "-Id", id);
            });
        }
        dialog.Opened += async (_, _) => await Invoke("List");
        await dialog.ShowDialog(this);
    }
}
