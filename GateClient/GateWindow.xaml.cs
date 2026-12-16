using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace BaseGate;

public partial class GateWindow : Window
{
    readonly SolidColorBrush Green = new();
    int palette;
    static Color C(string value) => (Color)ColorConverter.ConvertFromString("#" + value);
    record Swatch(string Name, string Upper, string Lower, string Border, string Mark, string Light)
    {
        public Brush Preview
        {
            get
            {
                var gradient = new LinearGradientBrush(C(Upper), C(Lower), 80);
                if (Upper == "73F7AC") gradient.GradientStops.Add(new GradientStop(C("2ADB87"), .55));
                return gradient;
            }
        }
        public Brush Rim => new SolidColorBrush(C(Border));
    }
    static readonly Swatch[] Themes = [
        new("Хвоя", "257252", "114732", "388765", "ACD3BF", "56AE86"),
        new("Нефрит", "195146", "10342F", "317361", "82BDA6", "55A58B"),
        new("Контур", "17292B", "101E21", "377B64", "62AC90", "53977F"),
        new("Яркая мята", "73F7AC", "11BD77", "ADFFD5", "08372B", "52EBA0"),
        new("Forest Green", "228B22", "155718", "419444", "D0E6CD", "6AAF70")
    ];

    void PickTheme(object sender, SelectionChangedEventArgs e)
    {
        if (Theme.SelectedIndex < 0 || Theme.SelectedIndex == palette) return;
        SetPalette(Theme.SelectedIndex);
        if (IsLoaded) Remember();
    }

    void SetPalette(int mode)
    {
        palette = (uint)mode < Themes.Length ? mode : 0;
        Theme.SelectedIndex = palette;
        var theme = Themes[palette];
        Power.Background = theme.Preview;
        Power.BorderBrush = theme.Rim;
        Power.Effect = palette == 3 ? new System.Windows.Media.Effects.DropShadowEffect
            { Color = C("35F398"), ShadowDepth = 0, BlurRadius = 24, Opacity = .24 } : null;
        Power.Foreground = new SolidColorBrush(C(theme.Mark));
        Green.Color = C(theme.Light);
        Brand.Fill = Arrow.Stroke = Pair.Foreground = Green;
        Rim.Stroke = theme.Rim;
        Kill.Tag = new SolidColorBrush(C(palette switch { 3 => "27C976", 4 => "228B22", 0 => "287753", _ => "23765B" }));
    }
    static readonly Brush Grey = new SolidColorBrush(Color.FromRgb(150, 169, 182));
    static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(255, 158, 53));
    string layoutFile = Path.Combine(Tunnel.Home, "window.json");
    record Layout(double X, double Y, bool Mini, bool Pin, int Palette = 0);
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    bool mini, showRates, busy, reading, checking, active, preview, handingOff;
    Profile? profile;
    Sample? last;
    long tick;
    DateTime? connected;
    DateTime nextCheck;

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var app = new Application();
            var view = new GateWindow();
            if (args is ["--preview", var folder]) { view.Preview(folder); return 0; }
            if (args is ["--verify"]) { Checks.Run(); view.CheckUi(); return 0; }
            view.Loaded += async (_, _) => await view.Start(args);
            return app.Run(view);
        }
        catch
        {
            if (args.Length == 0) MessageBox.Show("Не удалось открыть приложение.", "Base Gate");
            return 1;
        }
    }

    public GateWindow()
    {
        InitializeComponent();
        Theme.ItemsSource = Themes;
        SetPalette(0);
        Power.Tag = 58d;
        for (int i = 0; i < 72; i++)
        {
            var a = i * Math.PI / 36;
            var inner = i % 6 == 0 ? 75 : 78;
            Scale.Children.Add(new Line { X1 = 89 + inner * Math.Cos(a), Y1 = 89 + inner * Math.Sin(a),
                X2 = 89 + 82 * Math.Cos(a), Y2 = 89 + 82 * Math.Sin(a), Stroke = i % 6 == 0 ? Green : Grey,
                Opacity = i % 6 == 0 ? .8 : .38, StrokeThickness = 1.3 });
        }
        timer.Tick += async (_, _) =>
        {
            if (!busy && !reading) await Poll();
            if (DateTime.UtcNow > nextCheck && !checking && !busy) await Check();
        };
        Closing += (_, e) =>
        {
            if (preview || handingOff) return;
            if (busy) { e.Cancel = true; return; }
            if (active && !Ask("Закрыть окно и оставить туннель включённым?\nДля отключения нажми зелёную кнопку.")) { e.Cancel = true; return; }
            Remember();
            timer.Stop();
        };
    }

    void RestoreLayout()
    {
            var area = SystemParameters.WorkArea;
            Left = area.Right - Width - 16;
            Top = area.Bottom - Height - 16;
            try
            {
                if (File.Exists(layoutFile) && JsonSerializer.Deserialize<Layout>(File.ReadAllBytes(layoutFile)) is { } pos)
                {
                    SetPalette(pos.Palette);
                    SizeMode(pos.Mini, false);
                    Topmost = pos.Pin;
                    Left = Math.Clamp(pos.X, area.Left, Math.Max(area.Left, area.Right - Width));
                    Top = Math.Clamp(pos.Y, area.Top, Math.Max(area.Top, area.Bottom - Height));
                }
            }
            catch { }
            Pin.Foreground = Topmost ? Green : Grey;
    }

    async Task Start(string[] args)
    {
        try
        {
            RestoreLayout();
            profile = Tunnel.Load();
            if (args is ["--connect" or "--manage", var expected] && profile?.Reply?.Id.ToString() != expected)
                throw new UnauthorizedAccessException();
            Kill.IsChecked = profile?.Kill ?? true;
            active = Tunnel.Active;
            if (args is ["--connect", var id] && Tunnel.Admin && !active && profile?.Reply?.Id.ToString() == id)
                await Work("Подключаем…", () => Tunnel.Switch(true));
            else await Poll();
            timer.Start();
            _ = Check();
        }
        catch { Say("Профиль недоступен", "Проверь учётную запись Windows", Amber); Power.IsEnabled = false; Pair.Visibility = Visibility.Collapsed; }
    }

    void Remember()
    {
        if (preview) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(layoutFile)!);
            File.WriteAllBytes(layoutFile, JsonSerializer.SerializeToUtf8Bytes(new Layout(Left, Top, mini, Topmost, palette)));
        }
        catch { }
    }

    void MoveCard(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (Options.Visibility != Visibility.Visible && e.ClickCount == 2) { SizeMode(!mini); return; }
        DragMove();
        Remember();
    }

    static string ClientVersion => Updates.Local.ToString(Updates.Local.Build > 0 ? 3 : 2);

    void Settings(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        Options.Visibility = Options.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        VersionText.Text = "Base Gate   " + ClientVersion;
        Pinned.Visibility = Topmost ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in new UIElement[] { Power, Header, Footer, Protection })
            item.IsEnabled = Options.Visibility != Visibility.Visible;
    }

    void TogglePin(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        Pinned.Visibility = Topmost ? Visibility.Visible : Visibility.Collapsed;
        Pin.Foreground = Topmost ? Green : Grey;
        Remember();
    }

    void ToggleSize(object sender, RoutedEventArgs e) => SizeMode(!mini);
    void Minimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Exit(object sender, RoutedEventArgs e) => Close();

    void SizeMode(bool small, bool save = true)
    {
        double dw = Width, dh = Height;
        mini = small;
        Width = mini ? 210 : 260;
        Height = mini ? 64 : 370;
        if (!preview && IsLoaded)
        {
            var area = SystemParameters.WorkArea;
            if (Left + dw / 2 > area.Left + area.Width / 2) Left += dw - Width;
            if (Top + dh / 2 > area.Top + area.Height / 2) Top += dh - Height;
            if (area.Contains(new Point(Left + Width / 2, Top + Height / 2)))
            {
                Left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
                Top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
            }
        }
        Header.Visibility = Dial.Visibility = Footer.Visibility = Protection.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        Expand.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        Power.Width = Power.Height = mini ? 42 : 128;
        Power.Tag = mini ? 22d : 58d;
        Power.HorizontalAlignment = mini ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        Power.Margin = mini ? new(11,10,0,0) : new(0,65,0,0);
        Info.Margin = mini ? new(54,11,30,0) : new(0,222,0,0);
        Status.FontSize = mini ? 12 : 17;
        Detail.FontSize = mini ? 10 : 12;
        Detail.MaxWidth = mini ? 116 : 224;
        Detail.TextTrimming = TextTrimming.CharacterEllipsis;
        ShowDetail();
        if (save) Remember();
    }

    void ShowDetail()
    {
        bool rates = mini && showRates;
        MiniRates.Visibility = rates ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility = rates ? Visibility.Collapsed : Visibility.Visible;
    }

    void Say(string status, string detail, Brush brush, bool rates = false)
    {
        showRates = rates;
        ShowDetail();
        Status.Text = status;
        Dot.Fill = brush;
        Dot.ToolTip = brush == Green ? "Шлюз ответил менее трёх минут назад" : "Нет подтверждённой связи со шлюзом";
        Kill.IsEnabled = !active && !busy;
        Detail.Text = detail;
        Detail.ToolTip = detail;
        string action = active ? Tunnel.Admin ? "Отключить" : "Управлять" :
            profile == null ? "Создать заявку" : profile.Reply == null ? "Открыть ответ" : "Подключить";
        Power.ToolTip = action;
        AutomationProperties.SetName(Power, action);
        bool paired = profile?.Reply != null;
        Stats.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
        Pair.Visibility = !paired ? Visibility.Visible : Visibility.Collapsed;
        Pair.Content = profile == null ? "Создать заявку" : "Сохранить заявку ещё раз";
        Down.Text = Up.Text = MiniDown.Text = MiniUp.Text = "—";
        MiniRates.ToolTip = null;
    }

    static string Rate(double bytes)
    {
        double mbps = Math.Max(0, bytes) * 8 / 1000000;
        return mbps.ToString(mbps >= 100 ? "0" : mbps >= 10 ? "0.#" : "0.##");
    }

    internal static string Speed(double bytes) => Rate(bytes) + " Мбит/с";

    void SetRates(double received, double sent)
    {
        Down.Text = Speed(received);
        Up.Text = Speed(sent);
        MiniDown.Text = Rate(received);
        MiniUp.Text = Rate(sent);
        MiniRates.ToolTip = $"Приём {Down.Text}  ·  Отдача {Up.Text}";
    }

    void ToggleKill(object sender, RoutedEventArgs e)
    {
        bool value = Kill.IsChecked == true;
        try
        {
            if (active || Tunnel.Active || (!value && !Ask("Без Kill Switch трафик может пройти мимо шлюза. Отключить защиту?")))
            { Kill.IsChecked = !value; return; }
            if (profile == null) return;
            var changed = profile with { Kill = value };
            Tunnel.Save(changed);
            profile = changed;
        }
        catch { Kill.IsChecked = !value; Note("Не удалось сохранить выбор."); }
    }

    async Task Poll()
    {
        if (reading) return;
        reading = true;
        try
        {
            active = Tunnel.Active;
            if (!active)
            {
                last = null;
                connected = null;
                if (profile == null) Say("Первый запуск", "Нажми для настройки", Grey);
                else if (profile.Reply == null) Say("Ждём ответ", "Нажми, чтобы открыть ответ", Amber);
                else Say("Отключено", "Нажми для подключения", Grey);
                return;
            }
            if (!Tunnel.Admin) { Say("Туннель установлен", "Нажми для управления", Grey); return; }
            var sample = await Tunnel.Read(profile!.Reply!);
            if (sample.Age is >= 0 and < 180)
            {
                connected ??= DateTime.UtcNow;
                Say("Подключено", (DateTime.UtcNow - connected.Value).ToString(@"hh\:mm\:ss"), Green, rates: true);
            }
            else { connected = null; Say("Ожидание сети", "Нет свежего ответа шлюза", Amber); }
            var now = Environment.TickCount64;
            if (last != null && now > tick)
            {
                double seconds = (now - tick) / 1000d;
                SetRates((sample.Received - last.Received) / seconds, (sample.Sent - last.Sent) / seconds);
            }
            last = sample;
            tick = now;
        }
        catch { Say("Нет данных", "Проверь состояние туннеля", Amber); }
        finally { reading = false; }
    }

    bool Ask(string text) => MessageBox.Show(this, text, "Base Gate", MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    void Note(string text) => MessageBox.Show(this, text, "Base Gate", MessageBoxButton.OK, MessageBoxImage.Information);

    async Task Work(string label, Func<Task> run)
    {
        if (busy) return;
        busy = true;
        Power.IsEnabled = Pair.IsEnabled = Refresh.IsEnabled = false;
        Say(label, "Подожди немного", Grey);
        try { await run(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { Note("Windows отменила операцию."); }
        catch (InvalidDataException) { Note("Проверка файла не пройдена. Запроси актуальный файл у владельца."); }
        catch { Note("Операция не завершена. Проверь интернет, установку WireGuard и права администратора."); }
        finally
        {
            busy = false;
            Power.IsEnabled = Pair.IsEnabled = Refresh.IsEnabled = true;
            if (IsLoaded && !handingOff) await Poll();
        }
    }

    async void PowerClick(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (profile == null) { await Export(); return; }
        if (profile.Reply == null) { await Work("Проверка…", ImportReply); return; }
        bool wasActive = active;
        await Work("Подождите…", async () =>
        {
            if (!await EnsureInstalled()) return;
            if (!Tunnel.Admin)
            {
                Remember();
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                start.ArgumentList.Add(wasActive ? "--manage" : "--connect");
                start.ArgumentList.Add(profile.Reply.Id.ToString());
                using var child = Process.Start(start) ?? throw new IOException();
                handingOff = true;
                Close();
                return;
            }
            await Tunnel.Switch(!wasActive);
        });
    }

    async Task<bool> EnsureInstalled()
    {
        if (Tunnel.Installed) return true;
        if (!Ask("Для подключения нужен WireGuard. Скачать и установить официальный клиент для Windows x64? Windows запросит подтверждение.")) return false;
        await Updates.Install();
        return true;
    }

    async void Import(object sender, RoutedEventArgs e) => await Export();

    async Task Export()
    {
        var dialog = new SaveFileDialog { Filter = "Base Gate|*.gatereq", FileName = (profile?.Request.Name ?? Environment.MachineName) + ".gatereq" };
        if (dialog.ShowDialog(this) != true) return;
        await Work("Настройка…", async () =>
        {
            if (!await EnsureInstalled()) return;
            profile ??= await Tunnel.Create(Environment.MachineName, Kill.IsChecked == true);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(profile.Request);
            File.WriteAllBytes(dialog.FileName, bytes);
            Note("Передай файл заявки владельцу. Для сверки по телефону\n\n" + Code(bytes) + "\n\nКогда придёт ответ, нажми зелёную кнопку.");
        });
    }

    internal static string Code(byte[] data) => string.Join(" ", Convert.ToHexString(SHA256.HashData(data))[..16].Chunk(4).Select(x => new string(x)));

    Task ImportReply()
    {
        var dialog = new OpenFileDialog { Filter = "Base Gate|*.gate" };
        if (dialog.ShowDialog(this) != true) return Task.CompletedTask;
        using var input = File.OpenRead(dialog.FileName);
        if (input.Length > 8192) throw new InvalidDataException();
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        var reply = JsonSerializer.Deserialize<Reply>(bytes) ?? throw new InvalidDataException();
        Tunnel.Validate(profile!.Request, reply);
        if (Ask("Сверь код с владельцем по телефону\n\n" + Code(bytes) + "\n\nКод совпадает? Через этот шлюз пойдёт весь интернет."))
        {
            var saved = profile with { Reply = reply };
            Tunnel.Save(saved);
            profile = saved;
            nextCheck = DateTime.MinValue;
        }
        return Task.CompletedTask;
    }

    async Task Check()
    {
        if (checking) return;
        checking = true;
        nextCheck = DateTime.UtcNow.AddHours(12);
        try
        {
            if (profile?.Reply != null || busy) await Updates.Check(profile?.Reply?.Updates);
            UpdateDot.Visibility = Updates.NewClient || Updates.NewWg ? Visibility.Visible : Visibility.Collapsed;
            Expand.Foreground = UpdateDot.IsVisible || UpdateDot.Visibility == Visibility.Visible ? Amber : Grey;
        }
        catch { }
        finally { checking = false; }
    }

    async void OpenUpdates(object sender, RoutedEventArgs e)
    {
        await Work("Обновления…", async () =>
        {
            if (checking) { Note("Проверка уже идёт."); return; }
            await Check();
            var feed = profile?.Reply?.Updates;
            string client = string.IsNullOrEmpty(feed) ? "источник не задан" : Updates.Client?.Version ?? "нет ответа";
            string wg = !Tunnel.Installed ? "не установлен" : Updates.Latest?.ToString() ?? "нет ответа";
            string text = $"Base Gate    {ClientVersion}    →    {client}\nWireGuard    {Updates.WgLocal}    →    {wg}\n\n";
            if (active || Tunnel.Active) { Note(text + "Сначала отключи туннель для обновления."); return; }
            if (!Updates.NewClient && !Updates.NewWg) { Note(text + "Доступных обновлений не найдено."); return; }
            if (Updates.NewClient && Ask(text + "Скачать новый Base Gate отдельным файлом?"))
            {
                var dlg = new SaveFileDialog { Filter = "Base Gate|*.exe", FileName = $"AudionBaseGate-{Updates.Client!.Version}.exe" };
                if (dlg.ShowDialog(this) == true)
                {
                    await Updates.Download(Updates.Client, dlg.FileName);
                    Note("Файл проверен. Закрой это окно и запусти новую версию. Профиль сохранится.");
                }
            }
            if (!Tunnel.Active && Updates.NewWg && Ask(text + "Запустить встроенное обновление WireGuard?"))
            {
                if (await Updates.Elevated(Tunnel.WireGuard, "/update") != 0) throw new IOException();
                await Check();
            }
        });
    }

    void CheckUi()
    {
        preview = true;
        layoutFile = Path.Combine(Path.GetTempPath(), "BaseGateUi-" + Guid.NewGuid(), "window.json");
        if (palette != 0 || Theme.Items.Count != 5 || Kill.IsChecked != true) throw new InvalidDataException();
        using var license = typeof(GateWindow).Assembly.GetManifestResourceStream("Hairline-Icons.LICENSE");
        if (license == null || license.Length == 0) throw new InvalidDataException();
        Card.Measure(new Size(Width, Height));
        Card.Arrange(new Rect(0, 0, Width, Height));
        Card.UpdateLayout();
        if (Shield.Data != FindResource("shield-check") || Refresh.Content is not System.Windows.Shapes.Path { Stroke: not null })
            throw new InvalidDataException();
        Kill.IsChecked = false;
        if (Shield.Data != FindResource("shield")) throw new InvalidDataException();
        Kill.IsChecked = true;
        Settings(this, new RoutedEventArgs());
        TogglePin(this, new RoutedEventArgs());
        if (Pinned.Visibility != Visibility.Visible) throw new InvalidDataException();
        TogglePin(this, new RoutedEventArgs());
        if (Pinned.Visibility != Visibility.Collapsed) throw new InvalidDataException();
        for (int i = 0; i < Themes.Length; i++)
        {
            Theme.SelectedIndex = i;
            if (palette != i || Power.Background is not LinearGradientBrush fill ||
                fill.GradientStops[0].Color != C(Themes[i].Upper)) throw new InvalidDataException();
        }
        Settings(this, new RoutedEventArgs());
        Say("Подключено", "00:02:30", Green, rates: true);
        SetRates(125000, 250000);
        SizeMode(true);
        if (MiniRates.Visibility != Visibility.Visible || Detail.Visibility != Visibility.Collapsed ||
            MiniDown.Text != "1" || MiniUp.Text != "2" || Icon == null) throw new InvalidDataException();
        Say("Отключено", "Нажми для подключения", Grey);
        if (MiniRates.Visibility != Visibility.Collapsed || Detail.Visibility != Visibility.Visible || MiniUp.Text != "—")
            throw new InvalidDataException();
        Left = 32;
        Top = 48;
        Topmost = true;
        preview = false;
        Remember();
        preview = true;
        var reopened = new GateWindow { layoutFile = layoutFile, preview = true };
        reopened.RestoreLayout();
        if (reopened.palette != 4 || !reopened.mini || !reopened.Topmost || reopened.Width != 210 || reopened.Height != 64)
            throw new InvalidDataException();
        SizeMode(false);
        if (Width != 260 || Height != 370 || Header.Visibility != Visibility.Visible) throw new InvalidDataException();
    }

    void Preview(string folder)
    {
        preview = true;
        Directory.CreateDirectory(folder);
        RenderTargetBitmap Render(string file)
        {
            Card.Measure(new Size(Width, Height));
            Card.Arrange(new Rect(0, 0, Width, Height));
            Card.UpdateLayout();
            var image = new RenderTargetBitmap((int)Width * 2, (int)Height * 2, 192, 192, PixelFormats.Pbgra32);
            image.Render(Card);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var stream = File.Create(Path.Combine(folder, file + ".png"));
            png.Save(stream);
            return image;
        }
        Say("Первый запуск", "Нажми для настройки", Grey);
        Render("first");
        Say("Подключено", "01:24:08", Green, rates: true);
        Stats.Visibility = UpdateDot.Visibility = Visibility.Visible;
        Pair.Visibility = Visibility.Collapsed;
        SetRates(2400000, 86000);
        var gallery = new DrawingVisual();
        using (var dc = gallery.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(9,15,20)), null, new Rect(0,0,1420,438));
            for (int i = 0; i < Themes.Length; i++)
            {
                SetPalette(i);
                var shot = Render("variant" + i);
                int x = 20 + i * 280;
                dc.DrawImage(shot, new Rect(x, 50, 260,370));
                dc.DrawText(new FormattedText(Themes[i].Name,
                    System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI Semibold"), 15, Brushes.LightGray, 1.5), new Point(x + 5, 15));
            }
        }
        var board = new RenderTargetBitmap(1420,438,96,96,PixelFormats.Pbgra32);
        board.Render(gallery);
        var pngBoard = new PngBitmapEncoder();
        pngBoard.Frames.Add(BitmapFrame.Create(board));
        using (var stream = File.Create(Path.Combine(folder, "variants.png"))) pngBoard.Save(stream);
        SetPalette(0);
        var main = Render("online");
        Settings(this, new RoutedEventArgs());
        var options = Render("settings");
        TogglePin(this, new RoutedEventArgs());
        Render("settings-pinned");
        TogglePin(this, new RoutedEventArgs());
        Settings(this, new RoutedEventArgs());
        SizeMode(true);
        var compact = Render("mini");
        var screens = new DrawingVisual();
        using (var dc = screens.RenderOpen())
        {
            dc.DrawImage(main, new Rect(0, 0, 260, 370));
            dc.DrawImage(options, new Rect(276, 0, 260, 370));
            dc.DrawImage(compact, new Rect(163, 386, 210, 64));
        }
        var comparison = new RenderTargetBitmap(804, 675, 144, 144, PixelFormats.Pbgra32);
        comparison.Render(screens);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(comparison));
        using var output = File.Create(Path.Combine(folder, "screens.png"));
        encoder.Save(output);
    }
}
