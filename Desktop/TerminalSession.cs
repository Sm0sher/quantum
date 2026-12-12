using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using static ZapretDesktop.TerminalScreen.Tone;

namespace ZapretDesktop;

internal sealed partial class TerminalSession : IDisposable
{
    private readonly TerminalScreen screen;
    private readonly string root = Engine.FindRoot();
    private readonly string journal = Path.Combine(Engine.Data, "journal.txt");
    private readonly Timer networkTimer;
    private Preferences settings = Engine.Load();
    private volatile NetworkState network = new(-1, false, "Проверка…");
    private volatile bool changingService;
    private int polling;
    private DateTimeOffset retryTelegram;
    private string? notice;
    private bool exiting;

    private sealed record NetworkState(int Service, bool TelegramReady, string TelegramMessage)
    {
        internal string ServiceMessage => Service switch
        {
            4 => "Служба работает", 0 or 1 => "Служба выключена", -1 => "Состояние службы недоступно", _ => "Служба меняет состояние"
        };
    }

    internal TerminalSession(QuantumWindow window)
    {
        screen = new TerminalScreen(window);
        screen.SetCloseMode(settings.MinimizeToTray);
        networkTimer = new Timer(_ => RefreshNetwork(), null, TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    internal void Run()
    {
        RecoverUpdate();
        while (!exiting)
        {
            var choice = Menu("Главное меню", ["Подключение", "Списки адресов", "Профили Zapret", "Прокси", "Система", "Выход"], home: true);
            if (choice is -1 or 5) break;
            Attempt(() =>
            {
                switch (choice)
                {
                    case 0: Connection(); break;
                    case 1: Addresses(); break;
                    case 2: Profiles(); break;
                    case 3: ProxyMenu(); break;
                    case 4: SystemMenu(); break;
                }
            });
        }
    }

    public void Dispose() => networkTimer.Dispose();

    private void RefreshNetwork()
    {
        if (Interlocked.Exchange(ref polling, 1) != 0) return;
        try
        {
            var state = Result(Engine.State());
            var host = TelegramProxy.ReadHost();
            var alive = host is { Alive: true, IsHeadless: true };
            if (state == 4 && !changingService && !alive && DateTimeOffset.UtcNow >= retryTelegram)
            {
                retryTelegram = DateTimeOffset.UtcNow.AddSeconds(35);
                TelegramProxy.LaunchHost();
            }
            if (state is 0 or 1) retryTelegram = DateTimeOffset.MinValue;
            network = new NetworkState(state, state == 4 && alive && host!.Ready,
                state != 4 ? "выключен" : host is { IsHeadless: true } ? host.Message : "запускается…");
        }
        catch (Exception ex) { network = new NetworkState(network.Service, false, ex.Message); }
        finally { Volatile.Write(ref polling, 0); }
    }

    private int Menu(string title, string[] items, string? detail = null, bool home = false, bool updates = true,
        Func<bool>? redrawOnChange = null) =>
        screen.Choose(items, () =>
        {
            screen.Heading(title, home);
            if (home)
            {
                var status = network;
                screen.Line($"  {(status.Service == 4 ? "●" : "○")} {status.ServiceMessage}  ·  {settings.Profile}",
                    status.Service == 4 ? Accent : Muted);
                screen.Line("  Telegram / MTProto  ·  " + status.TelegramMessage, Muted);
            }
            if (detail is not null) screen.Line("  " + detail, Muted);
            if (notice is not null) screen.Line("  " + notice, Accent);
            screen.Line();
        }, () => home ? $"{network}:{notice}" : notice ?? "", graphical: home, home: home,
            interrupt: () => (updates && TickRelease()) || redrawOnChange?.Invoke() == true);

    private void Connection()
    {
        while (!exiting)
        {
            var status = network;
            var choice = Menu("Подключение",
                [status.Service == 4 ? "Выключить службу" : "Включить службу", "Проверить сервисы",
                    "Открыть Telegram с локальным MTProto", "Скопировать ссылку Telegram"],
                status.ServiceMessage + "  ·  MTProto: " + status.TelegramMessage,
                redrawOnChange: () => network != status);
            if (choice < 0)
            {
                if (!exiting && network != status) continue;
                return;
            }
            Attempt(() =>
            {
                switch (choice)
                {
                    case 0:
                        ChangeService(Result(Engine.State()) == 4 ? "stop" : "start", settings.Profile);
                        break;
                    case 1:
                        CheckSites();
                        break;
                    case 2:
                        OpenTarget(TelegramProxy.ActiveLink());
                        Note("Подтвердите подключение в Telegram Desktop.");
                        break;
                    case 3:
                        screen.Copy(TelegramProxy.ActiveLink());
                        Note("Ссылка Telegram скопирована.");
                        break;
                }
            });
        }
    }

    private void ChangeService(string action, string profile)
    {
        changingService = true;
        try
        {
            screen.Progress("Windows может запросить подтверждение…");
            Note(Result(Engine.Elevated(action, root, profile)));
        }
        finally
        {
            changingService = false;
            RefreshNetwork();
        }
    }

    private void Profiles()
    {
        while (!exiting)
        {
            var choice = Menu("Профили Zapret", ["Выбрать профиль", "Найти лучший профиль",
                "Сохранить профиль в избранное", "Выбрать из избранного", "Убрать из избранного",
                "Создать копию профиля"], "Выбран: " + settings.Profile);
            if (choice < 0) return;
            Attempt(() =>
            {
                if (choice == 1)
                {
                    var currentChecks = new List<string>();
                    var history = new List<string>();
                    screen.BenchmarkProgress("Ожидание запуска службы…", currentChecks);
                    void ShowCheck(ProfileBenchmark.Update update)
                    {
                        var profile = $"[{update.Index}/{update.Count}] {update.Profile}";
                        if (update.Detail is null)
                        {
                            currentChecks.Clear();
                            history.Add(profile);
                        }
                        else
                        {
                            currentChecks.Add(update.Detail);
                            history.Add(update.Detail);
                        }
                        screen.BenchmarkProgress(profile, currentChecks);
                    }
                    changingService = true;
                    try
                    {
                        var report = System.Text.Json.JsonSerializer.Deserialize<ProfileBenchmark.Result>(
                            Result(Engine.Elevated("recommend", root, settings.Profile, ShowCheck))) ??
                            throw new InvalidDataException("Служба вернула пустой результат подбора.");
                        if (report.Profile is not null) Save(settings with { Profile = report.Profile });
                        Note(report.Profile is null ? report.Reason : $"{report.Profile} · {report.Reason}");
                        var rows = new List<string> { report.Profile is null ? "Подходящий профиль не найден" : "Выбран " + report.Profile };
                        foreach (var score in report.Scores)
                        {
                            rows.Add($"{score.Profile} · YouTube {score.YouTube}/{ProfileBenchmark.Rounds}" +
                                $" · Превью {score.Thumbnails}/{ProfileBenchmark.Rounds} · Discord {score.Discord}/{ProfileBenchmark.Rounds}");
                            if (score.Median is long median) rows.Add($"Медиана HTTPS · {median} мс");
                            if (score.Error is { } error) rows.Add(error);
                        }
                        rows.Add("Подробности проверок");
                        rows.AddRange(history);
                        ViewLines("Результаты подбора", rows);
                    }
                    finally { changingService = false; RefreshNetwork(); }
                    return;
                }
                var favorites = settings.Saved ?? [];
                var pool = choice is 3 or 4 ? favorites : Engine.Profiles(root);
                if (pool.Length == 0) { Note("Список профилей пуст."); return; }
                var index = Menu("Выберите профиль", pool);
                if (index < 0) return;
                var selected = pool[index];
                switch (choice)
                {
                    case 0:
                    case 3:
                        if (Result(Engine.State()) == 4) ChangeService("start", selected);
                        Save(settings with { Profile = selected });
                        Note("Выбран профиль " + selected);
                        break;
                    case 2:
                        Save(settings with { Saved = favorites.Append(selected).Distinct().ToArray() });
                        Note("Профиль добавлен в избранное.");
                        break;
                    case 4:
                        Save(settings with { Saved = favorites.Where(x => x != selected).ToArray() });
                        Note("Профиль убран из избранного.");
                        break;
                    case 5:
                        CreateProfile(selected);
                        break;
                }
            });
        }
    }

    private void CreateProfile(string from)
    {
        var name = Ask("Имя нового профиля, Enter без текста — отмена")?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        if (name.Length > 40 || name.Any(ch => !char.IsLetterOrDigit(ch) && ch is not (' ' or '-' or '_')))
            throw new FormatException("Имя должно содержать до 40 букв, цифр, пробелов, дефисов или подчёркиваний.");
        var file = $"general (User - {name}).bat";
        File.Copy(Path.Combine(root, from), Path.Combine(root, file));
        Note("Создан профиль " + file);
    }

    private void ProxyMenu()
    {
        while (!exiting)
        {
            var choice = Menu("Прокси", ["Настроить веб-прокси", "Проверить прокси", "Открыть адрес через прокси",
                "Скопировать адрес веб-прокси", "Скопировать ссылку MTProto"],
                settings.Proxy.Length == 0 ? "Внешний прокси не задан" : "Прокси: " + settings.Proxy);
            if (choice < 0) return;
            Attempt(() =>
            {
                switch (choice)
                {
                    case 0:
                        var value = Ask("Веб-прокси, например http://proxy.example:8080. Знак - удаляет адрес")?.Trim();
                        if (string.IsNullOrEmpty(value)) return;
                        Save(settings with { Proxy = value == "-" ? "" : Engine.Proxy(value).GetLeftPart(UriPartial.Authority) });
                        Note("Настройки веб-прокси сохранены.");
                        break;
                    case 1:
                        screen.Progress("Проверяем HTTPS через прокси…");
                        var result = Result(Engine.Probe("https://example.com/", Proxy()));
                        Note($"{result.Status} · {result.Millis} мс");
                        break;
                    case 2:
                        var proxy = Proxy();
                        var address = Ask("Введите HTTP или HTTPS адрес")?.Trim();
                        if (string.IsNullOrEmpty(address)) return;
                        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
                            string.IsNullOrEmpty(url.Host) || url.UserInfo.Length != 0)
                            throw new FormatException("Укажите полный HTTP или HTTPS адрес.");
                        Engine.OpenProxyBrowser(url, proxy);
                        Note("Страница открыта в Edge через настроенный прокси.");
                        break;
                    case 3:
                        screen.Copy(Proxy().GetLeftPart(UriPartial.Authority));
                        Note("Адрес веб-прокси скопирован.");
                        break;
                    case 4:
                        screen.Copy(TelegramProxy.ActiveLink());
                        Note("Ссылка MTProto скопирована.");
                        break;
                }
            });
        }
    }

    private Uri Proxy() => settings.Proxy.Length != 0 ? Engine.Proxy(settings.Proxy) :
        throw new InvalidOperationException("Укажите рабочий внешний HTTPS, HTTP или SOCKS5-прокси.");

    private void CheckSites()
    {
        screen.Clear();
        screen.Heading("Доступность сервисов", false);
        screen.Progress("Выполняем HTTP-проверки…");
        var checks = new List<string>();
        Result(ProfileBenchmark.Measure(settings.Profile, detail =>
        {
            checks.Add(detail);
            return Task.CompletedTask;
        }, rounds: 1));
        foreach (var check in checks) screen.Line(check);
        Note("Проверка сервисов завершена.");
        screen.Pause();
    }

    private void Save(Preferences next)
    {
        Engine.Save(next);
        if (settings.MinimizeToTray != next.MinimizeToTray) screen.SetCloseMode(next.MinimizeToTray);
        settings = next;
    }

    private static T Result<T>(Task<T> task) => task.GetAwaiter().GetResult();
    private static void OpenTarget(string uri) => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();

    private void Attempt(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            Note(ex.Message);
            screen.Clear();
            screen.Heading("Операция прервана", false);
            foreach (var line in ex.Message.Split('\n')) screen.Line("  " + line.Trim(), Warning);
            screen.Pause();
        }
    }

    private string? Ask(string label) => screen.Read(label);

    private bool Confirm(string label)
    {
        var answer = Ask(label + "  y/N")?.Trim();
        return answer is "y" or "Y" or "д" or "Д";
    }

    private void Note(string message)
    {
        notice = message.Split('\n')[0];
        try
        {
            Directory.CreateDirectory(Engine.Data);
            if (File.Exists(journal) && new FileInfo(journal).Length > 256_000)
                Engine.Write(journal, string.Join(Environment.NewLine, File.ReadLines(journal).TakeLast(300)) + Environment.NewLine);
            File.AppendAllText(journal, $"{DateTime.Now:HH:mm:ss}   {message}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
