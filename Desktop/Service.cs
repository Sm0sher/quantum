using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ZapretDesktop;

internal static partial class Engine
{
    internal static async Task InitializeProfileLists(string root)
    {
        var result = await Run("cmd.exe", ["/d", "/c", "call service.bat load_user_lists"], root);
        var missing = Lists.Where(name => name.EndsWith("-user.txt", StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(Path.Combine(root, "lists", name))).ToArray();
        if (missing.Length != 0)
            throw new IOException("Не удалось создать списки профиля: " + string.Join(", ", missing) + "\n" + result.Output.Trim());
    }

    internal static async Task<string> ProfileArgs(string root, string profile)
    {
        if (!Profiles(root).Contains(profile, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Профиль отсутствует в поставке.");
        var lines = File.ReadAllLines(Path.Combine(root, profile));
        const string marker = "winws2.exe\"";
        var index = Array.FindIndex(lines, line => line.TrimStart().StartsWith("start ", StringComparison.OrdinalIgnoreCase)
            && line.Contains(marker, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new InvalidDataException("Профиль не содержит команды запуска winws2.");
        var line = lines[index][(lines[index].IndexOf(marker, StringComparison.OrdinalIgnoreCase) + marker.Length)..];
        var args = new StringBuilder();
        while (true)
        {
            line = line.Trim();
            var continuation = line.EndsWith('^');
            args.Append(continuation ? line[..^1].TrimEnd() : line).Append(' ');
            if (!continuation) break;
            do { index++; } while (index < lines.Length && string.IsNullOrWhiteSpace(lines[index]));
            if (index >= lines.Length) throw new InvalidDataException("Команда запуска профиля оборвана.");
            line = lines[index];
        }

        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BIN"] = @".\", ["LISTS"] = @"..\lists\", ["LUA"] = @"..\lua\",
            ["GameFilter"] = "12", ["GameFilterTCP"] = "12", ["GameFilterUDP"] = "12",
            ["YoutubeWSOptions"] = "", ["YoutubeWSProfile"] = ""
        };
        var settings = await Run("cmd.exe",
            ["/d", "/u", "/c", "call service.bat load_game_filter >nul & call service.bat load_youtube_ws >nul & set GameFilter & set YoutubeWS"],
            root, Encoding.Unicode);
        foreach (var setting in settings.Output.Split('\n'))
        {
            var sep = setting.IndexOf('=');
            if (sep > 0 && vars.ContainsKey(setting[..sep])) vars[setting[..sep]] = setting[(sep + 1)..].TrimEnd('\r');
        }
        return Regex.Replace(args.ToString().Trim(), "%([A-Za-z0-9_]+)%", match =>
            vars.TryGetValue(match.Groups[1].Value, out var value) ? value :
                throw new InvalidDataException("Неизвестная переменная профиля " + match.Value));
    }

    internal static async Task<(int Exit, string Output)> Run(string executable, string[] args,
        string? cwd = null, Encoding? encoding = null)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, executable))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (cwd is not null) info.WorkingDirectory = cwd;
        if (encoding is not null) info.StandardOutputEncoding = encoding;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить " + executable);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, (await stdout) + (await stderr));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int Type, State, Accepted, Win32Exit, ServiceExit, Checkpoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, int access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, int access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    internal static Task<int> State(string name = Service)
    {
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) return Task.FromResult(-1);
        try
        {
            var service = OpenService(manager, name, 0x0004);
            if (service == IntPtr.Zero) return Task.FromResult(Marshal.GetLastWin32Error() == 1060 ? 0 : -1);
            try { return Task.FromResult(QueryServiceStatus(service, out var status) ? status.State : -1); }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    private static async Task WaitState(int expected)
    {
        for (var i = 0; i < 30; i++)
        {
            if (await State() == expected) return;
            await Task.Delay(350);
        }
        throw new InvalidOperationException("Служба не достигла ожидаемого состояния.");
    }

    private static async Task Sc(params string[] args)
    {
        var result = await Run("sc.exe", args);
        if (result.Exit != 0) throw new InvalidOperationException($"sc.exe ({result.Exit})\n{result.Output.Trim()}");
    }

    internal static async Task<string> Elevated(string action, string root, string profile,
        Action<ProfileBenchmark.Update>? onProgress = null)
    {
        var channel = Guid.NewGuid().ToString("N");
        var access = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        access.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.Write, System.Security.AccessControl.AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create("ZapretDesktop." + channel, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, access);
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in new[] { "--service", action, root, profile, channel }) info.ArgumentList.Add(arg);
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Не удалось открыть запрос UAC.");
        using var timeout = new System.Threading.CancellationTokenSource(
            TimeSpan.FromMinutes(action == "recommend" ? 15 : 8));
        var connect = pipe.WaitForConnectionAsync(timeout.Token);
        var exit = child.WaitForExitAsync(timeout.Token);
        if (await Task.WhenAny(connect, exit) == exit && !pipe.IsConnected)
            throw new InvalidOperationException("Служебная операция прервалась.");
        await connect;
        using var reader = new StreamReader(pipe);
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.StartsWith("P ", StringComparison.Ordinal))
            {
                if (JsonSerializer.Deserialize<ProfileBenchmark.Update>(line[2..]) is { } update)
                    onProgress?.Invoke(update);
                continue;
            }
            if (line.StartsWith("R ", StringComparison.Ordinal) &&
                JsonSerializer.Deserialize<string>(line[2..]) is { Length: > 0 } message)
            {
                if (message.StartsWith("ERROR\n", StringComparison.Ordinal))
                    throw new InvalidOperationException(message[6..]);
                return message;
            }
            throw new InvalidDataException("Служба вернула неизвестный ответ.");
        }
        throw new InvalidOperationException("Служебная операция прервалась.");
    }

    internal static async Task<string> HandleService(string action, string root, string profile,
        Func<ProfileBenchmark.Update, Task> report)
    {
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Операции со службой требуют прав администратора.");
            if (!string.Equals(root, FindRoot(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Папка поставки не совпадает с расположением приложения.");
            if (action is not ("start" or "stop" or "remove" or "recommend"))
                throw new InvalidOperationException("Неизвестная операция службы.");

            var binary = Path.Combine(root, "bin", "winws2.exe");
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Service);
            var prior = key?.GetValue("ImagePath") as string;
            var state = await State();
            if (state < 0 || (state != 0 && !(prior?.StartsWith($"\"{binary}\" ", StringComparison.OrdinalIgnoreCase) ?? false)))
                throw new InvalidOperationException("Одноимённая служба принадлежит другой папке или недоступна.");

            async Task Stop()
            {
                if (await State() is 0 or 1) return;
                await Sc("stop", Service);
                await WaitState(1);
            }
            if (action is "stop" or "remove")
            {
                await Stop();
                if (action == "remove" && state != 0) await Sc("delete", Service);
                return action == "remove" ? "Служба удалена." : "Служба остановлена.";
            }
            if (await State("zapret") is not (0 or 1))
                throw new InvalidOperationException("Остановите ранее запущенную службу zapret перед запуском Quantum.");
            var workers = Process.GetProcessesByName("winws2");
            try
            {
                if (workers.Length > (state == 4 ? 1 : 0))
                    throw new InvalidOperationException("Закройте winws2, запущенный через другой профиль.");
            }
            finally { foreach (var worker in workers) worker.Dispose(); }

            await InitializeProfileLists(root);

            async Task StartProfile(string name)
            {
                var image = $"\"{binary}\" --chdir {await ProfileArgs(root, name)}";
                await Stop();
                var current = await State();
                await Sc(current == 0 ? "create" : "config", Service, "binPath=", image,
                    "start=", "demand", "DisplayName=", "Quantum");
                await Sc("start", Service);
                await WaitState(4);
            }
            async Task Restore()
            {
                await Stop();
                if (prior is null)
                {
                    if (await State() != 0) await Sc("delete", Service);
                    return;
                }
                await Sc("config", Service, "binPath=", prior);
                if (state == 4) await Sc("start", Service);
            }

            try
            {
                if (action == "start")
                {
                    await StartProfile(profile);
                    return "Активный профиль · " + Path.GetFileNameWithoutExtension(profile);
                }
                var scores = new List<ProfileBenchmark.Score>();
                var candidates = Profiles(root).OrderByDescending(name =>
                    name.Equals(profile, StringComparison.OrdinalIgnoreCase)).ToArray();
                for (var index = 0; index < candidates.Length; index++)
                {
                    var candidate = candidates[index];
                    var update = new ProfileBenchmark.Update(candidate, index + 1, candidates.Length);
                    await report(update);
                    try
                    {
                        await StartProfile(candidate);
                        await Task.Delay(500);
                        if (await State() != 4)
                            throw new InvalidOperationException("Служба завершилась сразу после запуска профиля.");
                        scores.Add(await ProfileBenchmark.Measure(candidate, detail => report(update with { Detail = detail })));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException)
                    {
                        var error = ex.Message.Split('\n')[0];
                        scores.Add(new ProfileBenchmark.Score(candidate, 0, 0, 0, null, null, error));
                        await report(update with { Detail = "Ошибка запуска · " + error });
                    }
                }
                var best = ProfileBenchmark.Select(scores, profile);
                if (best.Profile is null || state == 4 && best.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase))
                    await Restore();
                else await StartProfile(best.Profile);
                return JsonSerializer.Serialize(best);
            }
            catch
            {
                await Restore();
                throw;
            }
        }
        catch (Exception ex) { return "ERROR\n" + ex.Message; }
    }
}
