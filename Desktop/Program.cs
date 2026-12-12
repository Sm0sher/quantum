using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ZapretDesktop;

internal static class Program
{
    [STAThread]
    internal static int Main(string[] args)
    {
        switch (args)
        {
            case ["--telegram-host"]:
                return RunWorker(TelegramProxy.RunHost);
            case ["--service", var action, var root, var profile, var channel]:
                return RunWorker(() => HandleService(action, root, profile, channel));
            case ["--apply-quantum-update", var parent, ..] when int.TryParse(parent, out var owner):
                return RunWorker(() => QuantumUpdate.Apply(owner, Array.IndexOf(args, "--start-hidden") >= 0));
            case ["--wait-for-exit", var pid, ..] when int.TryParse(pid, out var previousPid):
                if (!WaitForParent(previousPid, TimeSpan.FromSeconds(25))) return 1;
                break;
        }

        using var instance = new Mutex(true, "Local\\ZapretDesktop.UI", out var owns);
        if (!owns)
        {
            MessageBox.Show("Quantum или предыдущая версия уже открыта. Завершите её перед запуском.", "Quantum",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return 1;
        }
        try
        {
            var app = new Application();
            var window = new QuantumWindow();
            window.SetCloseMode(Engine.Load().MinimizeToTray);
            if (Array.IndexOf(args, "--start-hidden") >= 0)
                window.ContentRendered += (_, _) => window.HideInTray();
            window.Loaded += (_, _) => _ = Task.Run(() =>
            {
                try
                {
                    using var session = new TerminalSession(window);
                    QuantumUpdate.MarkReady(args);
                    session.Run();
                }
                catch (OperationCanceledException) when (window.IsClosing) { }
                catch (Exception ex)
                {
                    if (!window.IsClosing)
                        _ = window.Dispatcher.BeginInvoke(() =>
                        {
                            MessageBox.Show(window, ReportStartupFailure(ex), "Quantum", MessageBoxButton.OK, MessageBoxImage.Error);
                            window.ExitApplication();
                        });
                    return;
                }
                if (!window.IsClosing) _ = window.Dispatcher.BeginInvoke(window.ExitApplication);
            });
            return app.Run(window);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ReportStartupFailure(ex), "Quantum", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private static string ReportStartupFailure(Exception error)
    {
        var path = Path.Combine(Engine.Data, "startup.log");
        try
        {
            Engine.Write(path, $"{DateTimeOffset.Now:O} · Quantum {QuantumUpdate.Installed}\n" +
                $"Windows {Environment.OSVersion.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}\n" +
                $"{error.GetType().Name}: {error.Message}\n");
            return error.Message + "\n\nЖурнал запуска: " + path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return error.Message;
        }
    }

    private static bool WaitForParent(int pid, TimeSpan limit)
    {
        if (pid == Environment.ProcessId) return false;
        try
        {
            using var previous = Process.GetProcessById(pid);
            return previous.WaitForExit((int)limit.TotalMilliseconds);
        }
        catch (ArgumentException) { return true; }
    }

    private static int RunWorker(Func<Task> action)
    {
        try { action().GetAwaiter().GetResult(); return 0; }
        catch (Exception) { return 1; }
    }

    private static async Task HandleService(string action, string root, string profile, string channel)
    {
        if (!Guid.TryParseExact(channel, "N", out _))
            throw new ArgumentException("Неверный канал служебной операции.");
        await using var pipe = new NamedPipeClientStream(".", "ZapretDesktop." + channel,
            PipeDirection.Out, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(5000);
        await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var disconnected = false;
        async Task Report(ProfileBenchmark.Update update)
        {
            if (disconnected) return;
            try { await writer.WriteLineAsync("P " + JsonSerializer.Serialize(update)); }
            catch (IOException) { disconnected = true; }
        }
        var report = await Engine.HandleService(action, root, profile, Report);
        if (!disconnected) await writer.WriteLineAsync("R " + JsonSerializer.Serialize(report));
    }
}
