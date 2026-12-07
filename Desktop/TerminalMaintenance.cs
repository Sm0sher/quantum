using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Win32;
using static ZapretDesktop.TerminalScreen.Tone;

namespace ZapretDesktop;

internal sealed partial class TerminalSession
{
    private static readonly string[] AddressMenus =
    [
        "Домены · включить", "Домены · исключить",
        "IP и подсети · включить", "IP и подсети · исключить"
    ];
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private DateTimeOffset nextReleaseCheck = DateTimeOffset.UtcNow.AddSeconds(12);
    private Task<ReleaseUpdate.Release?>? releaseCheck;
    private DateTimeOffset nextAppCheck = DateTimeOffset.UtcNow.AddSeconds(10);
    private Task<QuantumUpdate.Release?>? appReleaseCheck;
    private DateTimeOffset nextUpdateStatus;

    private void Addresses()
    {
        while (!exiting)
        {
            var index = Menu("Списки адресов", AddressMenus);
            if (index < 0) return;
            EditList(index);
        }
    }

    private void EditList(int index)
    {
        var path = Path.Combine(root, "lists", Engine.Lists[index]);
        var saved = File.Exists(path) ? File.ReadAllText(path) : "";
        var lines = ParseLines(saved);
        while (!exiting)
        {
            var draft = string.Join("\n", lines);
            var dirty = draft != string.Join("\n", ParseLines(saved));
            var choice = Menu(AddressMenus[index], ["Просмотреть строки", "Добавить адрес", "Вставить несколько строк",
                "Редактировать строку", "Удалить строку", "Импортировать файл", "Экспортировать файл",
                "Сохранить и применить", "Перечитать файл"],
                $"{lines.Count} строк  ·  {(dirty ? "Есть несохранённые изменения" : Path.GetFileName(path))}", updates: false);
            if (choice < 0)
            {
                if (!dirty || Confirm("Выйти из редактора без сохранения?")) return;
                continue;
            }
            Attempt(() =>
            {
                switch (choice)
                {
                    case 0:
                        if (lines.Count == 0) Note("В списке пока нет строк.");
                        else ViewLines(AddressMenus[index], lines);
                        break;
                    case 1:
                        var line = Ask("Домен или IP. Enter без текста — отмена")?.Trim();
                        if (!string.IsNullOrEmpty(line))
                        {
                            Engine.ValidateList(line, index >= 2);
                            lines.Add(line);
                        }
                        break;
                    case 2:
                        AddLines(lines, index >= 2);
                        break;
                    case 3:
                    case 4:
                        ChangeLine(lines, choice == 4, index >= 2);
                        break;
                    case 5:
                        var input = ReadPath("Путь к файлу для импорта");
                        if (input is not null)
                        {
                            lines = ParseLines(Engine.ValidateList(File.ReadAllText(input), index >= 2));
                            Note("Файл загружен в редактор.");
                        }
                        break;
                    case 6:
                        var output = ReadPath("Путь для экспорта");
                        if (output is not null && (!File.Exists(output) || Confirm("Перезаписать файл?")))
                        {
                            if (string.Equals(Path.GetFullPath(output), path, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("Для текущего списка используйте «Сохранить и применить».");
                            Engine.Write(output, string.Join("\n", lines) + "\n");
                            Note("Список экспортирован.");
                        }
                        break;
                    case 7:
                        var current = File.Exists(path) ? File.ReadAllText(path) : "";
                        if (current != saved && !Confirm("Файл изменился на диске. Применить содержимое редактора?")) return;
                        var content = Engine.ValidateList(string.Join("\n", lines), index >= 2);
                        ApplyList(path, content);
                        saved = content;
                        lines = ParseLines(content);
                        Note("Список сохранён и применён.");
                        break;
                    case 8:
                        if (!dirty || Confirm("Заменить изменения содержимым файла?"))
                        {
                            saved = File.Exists(path) ? File.ReadAllText(path) : "";
                            lines = ParseLines(saved);
                            Note("Список перечитан.");
                        }
                        break;
                }
            });
        }
    }

    private static List<string> ParseLines(string input) => input.Length == 0 ? [] :
        input.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();

    private string? ReadPath(string label)
    {
        var text = Ask(label + ". Enter без текста — отмена")?.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(text) ? null : Path.GetFullPath(Environment.ExpandEnvironmentVariables(text));
    }

    private void AddLines(List<string> lines, bool ip)
    {
        screen.Clear();
        screen.Heading("Вставка адресов", false);
        screen.Line("  Вставьте строки. Точка на отдельной строке завершает ввод.", Muted);
        var additions = new List<string>();
        while (true)
        {
            var line = Ask("Адрес или .");
            if (line is null) return;
            if (line == ".") break;
            additions.Add(line);
        }
        var input = Engine.ValidateList(string.Join("\n", additions), ip);
        lines.AddRange(ParseLines(input));
        Note("Строки добавлены в редактор.");
    }

    private void ChangeLine(List<string> lines, bool delete, bool ip)
    {
        if (lines.Count == 0) { Note("В списке пока нет строк."); return; }
        var position = Menu(delete ? "Удалить строку" : "Редактировать строку", lines.ToArray(), updates: false);
        if (position < 0) return;
        if (delete)
        {
            lines.RemoveAt(position);
            Note("Строка удалена из редактора.");
            return;
        }
        screen.Line($"  Было: {lines[position]}", Muted);
        var replacement = Ask("Новое значение. Enter без текста — отмена");
        if (string.IsNullOrEmpty(replacement)) return;
        Engine.ValidateList(replacement, ip);
        lines[position] = replacement.Trim();
    }

    private void ViewLines(string title, List<string> lines) =>
        _ = Menu(title, lines.ToArray(), "Enter / Esc — вернуться к редактору", updates: false);

    private void ApplyList(string path, string content)
    {
        var previous = File.Exists(path) ? File.ReadAllText(path) : null;
        Engine.Write(path, content);
        try
        {
            if (Result(Engine.State()) == 4) ChangeService("start", settings.Profile);
        }
        catch
        {
            if (previous is null) File.Delete(path);
            else Engine.Write(path, previous);
            throw;
        }
    }

    private void SystemMenu()
    {
        while (!exiting)
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            var startup = run?.GetValue("ZapretDesktop") is not null;
            var choice = Menu("Система", [$"Автозапуск Quantum  [{(startup ? "вкл" : "выкл")}]",
                "Проверить обновления Zapret", "Открыть релизы Flowseal", "Обновить список IP",
                "Просмотреть журнал", "Удалить службу Quantum", "Восстановить настройки по умолчанию",
                "При закрытии окна: " + (settings.MinimizeToTray ? "Сворачивать в трей" : "Закрыть"),
                $"Проверить обновления Quantum · {QuantumUpdate.Installed}"]);
            if (choice < 0) return;
            Attempt(() =>
            {
                switch (choice)
                {
                    case 0: SetAutoStart(!startup); break;
                    case 1: CheckReleaseNow(); break;
                    case 2: OpenTarget(Engine.ReleasePage); break;
                    case 3: RefreshIpSet(); break;
                    case 4:
                        var lines = File.Exists(journal) ? File.ReadLines(journal).TakeLast(100).Reverse().ToList() : [];
                        if (lines.Count == 0) Note("Журнал пуст.");
                        else ViewLines("Журнал Quantum", lines);
                        break;
                    case 5:
                        if (Confirm("Остановить и удалить службу Quantum?")) ChangeService("remove", settings.Profile);
                        break;
                    case 6:
                        if (!Confirm("Сбросить настройки приложения и очистить избранное?")) break;
                        if (Result(Engine.State()) == 4) ChangeService("start", "general.bat");
                        SetAutoStart(false);
                        Save(new Preferences());
                        Note("Настройки восстановлены.");
                        break;
                    case 7:
                        ChangeCloseMode();
                        break;
                    case 8:
                        CheckAppUpdateNow();
                        break;
                }
            });
        }
    }

    private void ChangeCloseMode()
    {
        var choice = Menu("При закрытии окна", ["Сворачивать в трей", "Закрыть"],
            "Текущий режим: " + (settings.MinimizeToTray ? "Сворачивать в трей" : "Закрыть"));
        if (choice < 0) return;
        Save(settings with { MinimizeToTray = choice == 0 });
        Note(choice == 0 ? "Крестик будет сворачивать окно в трей." : "Крестик будет закрывать Quantum.");
    }

    private void SetAutoStart(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enable) key.SetValue("ZapretDesktop", $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue("ZapretDesktop", false);
        Note(enable ? "Автозапуск Quantum включён." : "Автозапуск выключен.");
    }

    private void RefreshIpSet()
    {
        if (!Confirm("Заменить список включённых IP версией Flowseal?")) return;
        const string url = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 8_000_000 };
        var content = Engine.ValidateList(Result(client.GetStringAsync(url)), true);
        if (ParseLines(content).All(line => line.Length == 0 || line.StartsWith('#')))
            throw new InvalidDataException("Сервер вернул пустой список IP.");
        ApplyList(Path.Combine(root, "lists", Engine.Lists[2]), content);
        Note("Список IP обновлён.");
    }

    private bool TickRelease()
    {
        if (exiting) return true;
        if (DateTimeOffset.UtcNow >= nextUpdateStatus)
        {
            nextUpdateStatus = DateTimeOffset.UtcNow.AddSeconds(3);
            var status = QuantumUpdate.ReadStatus();
            if (status is not null) Note(status);
        }
        if (appReleaseCheck is { IsCompleted: true })
        {
            var done = appReleaseCheck;
            appReleaseCheck = null;
            try
            {
                var release = Result(done);
                if (release is not null) InstallAppUpdate(release);
            }
            catch (Exception ex) { Note("Обновление Quantum · " + ex.Message); }
            if (exiting) return true;
        }
        if (appReleaseCheck is null && DateTimeOffset.UtcNow >= nextAppCheck)
        {
            nextAppCheck = DateTimeOffset.UtcNow.AddHours(1);
            appReleaseCheck = QuantumUpdate.Latest();
        }
        if (releaseCheck is { IsCompleted: true })
        {
            var done = releaseCheck;
            releaseCheck = null;
            try
            {
                var release = Result(done);
                if (release is not null) Attempt(() => InstallRelease(new ReleaseUpdate(root), release));
            }
            catch (Exception ex) { Note("Автопроверка Flowseal · " + ex.Message); }
        }
        if (releaseCheck is null && DateTimeOffset.UtcNow >= nextReleaseCheck)
        {
            nextReleaseCheck = DateTimeOffset.UtcNow.AddHours(1);
            var update = new ReleaseUpdate(root);
            if (!update.Pending) releaseCheck = update.Latest();
        }
        return exiting;
    }

    private void CheckAppUpdateNow()
    {
        screen.Progress("Проверяем стабильные релизы Quantum…");
        var pending = appReleaseCheck ?? QuantumUpdate.Latest();
        appReleaseCheck = null;
        nextAppCheck = DateTimeOffset.UtcNow.AddHours(1);
        var release = Result(pending);
        if (release is null) Note($"Quantum {QuantumUpdate.Installed} · обновлений нет.");
        else InstallAppUpdate(release);
    }

    private void InstallAppUpdate(QuantumUpdate.Release release)
    {
        screen.Clear();
        screen.Heading("Обновление Quantum " + release.Version, false);
        screen.Progress("Скачиваем Quantum.exe и проверяем SHA-256…");
        QuantumUpdate.Start(release, screen.IsInTray).GetAwaiter().GetResult();
        exiting = true;
    }

    private void CheckReleaseNow()
    {
        RecoverUpdate();
        var update = new ReleaseUpdate(root);
        screen.Progress("Проверяем стабильные релизы Flowseal…");
        var release = Result(update.Latest());
        if (release is null) Note($"Zapret {update.Installed} · обновлений нет.");
        else InstallRelease(update, release);
    }

    private void RecoverUpdate()
    {
        var update = new ReleaseUpdate(root);
        if (!update.Pending) return;
        Attempt(() =>
        {
            var running = Result(Engine.State()) == 4;
            EnsureNoOtherZapret(running);
            if (running) ChangeService("stop", settings.Profile);
            update.Restore();
            if (running) ChangeService("start", settings.Profile);
            Note("Восстановлены файлы предыдущей версии Zapret.");
        });
    }

    private static void EnsureNoOtherZapret(bool ownServiceRunning)
    {
        if (Result(Engine.State("zapret")) is not (0 or 1))
            throw new InvalidOperationException("Обновление отложено. Остановите прежнюю службу zapret.");
        var workers = Process.GetProcessesByName("winws2");
        var oldWorkers = Process.GetProcessesByName("winws");
        try
        {
            if (workers.Length > (ownServiceRunning ? 1 : 0) || oldWorkers.Length > 0)
                throw new InvalidOperationException("Обновление отложено. Закройте экземпляр Zapret, запущенный отдельно.");
        }
        finally { foreach (var process in workers.Concat(oldWorkers)) process.Dispose(); }
    }

    private void InstallRelease(ReleaseUpdate update, ReleaseUpdate.Release release)
    {
        if (release.Version <= update.Installed || update.Pending) return;
        var state = Result(Engine.State());
        if (state is not (0 or 1 or 4))
            throw new InvalidOperationException("Обновление отложено. Состояние службы пока недоступно.");
        var running = state == 4;
        EnsureNoOtherZapret(running);
        screen.Clear();
        screen.Heading("Установка Zapret " + release.Version, false);
        screen.Progress("Загружаем и проверяем ZIP Flowseal…");
        update.Stage(release).GetAwaiter().GetResult();
        var previous = settings;
        var stopped = false;
        var restarted = false;
        try
        {
            if (running) { ChangeService("stop", previous.Profile); stopped = true; }
            EnsureNoOtherZapret(false);
            update.Install();
            var profile = Engine.Profiles(root).Contains(previous.Profile, StringComparer.OrdinalIgnoreCase)
                ? previous.Profile : "general.bat";
            Save(previous with { Profile = profile });
            if (running) { ChangeService("start", settings.Profile); restarted = true; }
            var launch = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            launch.ArgumentList.Add("--wait-for-exit");
            launch.ArgumentList.Add(Environment.ProcessId.ToString());
            if (screen.IsInTray) launch.ArgumentList.Add("--start-hidden");
            using var successor = Process.Start(launch) ?? throw new InvalidOperationException("Не удалось перезапустить Quantum.");
            update.Complete();
            Note($"Zapret обновлён до {release.Version}.");
            exiting = true;
        }
        catch (Exception error)
        {
            try
            {
                if (restarted) ChangeService("stop", settings.Profile);
                update.Restore();
                update.Discard();
                if (settings != previous) Save(previous);
                if (stopped) ChangeService("start", previous.Profile);
            }
            catch (Exception rollback)
            {
                throw new InvalidOperationException($"{error.Message}\nВосстановление не завершилось · {rollback.Message}", rollback);
            }
            throw;
        }
    }
}
