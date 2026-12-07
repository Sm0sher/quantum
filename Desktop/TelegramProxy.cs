using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretDesktop;

internal sealed class TelegramProxy
{
    internal const string Source = "https://github.com/Flowseal/tg-ws-proxy/releases/tag/v1.12.0";
    private const string Backend = "headless";
    private const int Port = 1443;
    internal const string Endpoint = "127.0.0.1:1443";
    private static readonly string Folder = Path.Combine(Engine.Data, "Telegram", "1.12.0");
    private static readonly string Executable = Path.Combine(Folder, "RiftlineTelegramCore.exe");
    private static readonly string LegacyExecutable = Path.Combine(Folder, "TgWsProxy_windows.exe");
    private static readonly string ConfigFolder = Path.Combine(Folder, "TgWsProxy_data");
    private static readonly string Config = Path.Combine(ConfigFolder, "config.json");
    private static readonly string HostFile = Path.Combine(Engine.Data, "Telegram", "host.json");
    private Process? process;
    private string? secret;
    internal bool Running => process is { HasExited: false };

    internal sealed record HostState(int Pid, string Message, bool Ready, DateTimeOffset Time, string? Mode = null)
    {
        internal bool IsHeadless => Mode == Backend;
        internal bool Alive
        {
            get
            {
                try
                {
                    using var host = Process.GetProcessById(Pid);
                    return !host.HasExited && (host.ProcessName.Equals("Quantum", StringComparison.OrdinalIgnoreCase) ||
                                               host.ProcessName.Equals("Riftline", StringComparison.OrdinalIgnoreCase));
                }
                catch (ArgumentException) { return false; }
            }
        }
    }

    internal static HostState? ReadHost()
    {
        try { return File.Exists(HostFile) ? JsonSerializer.Deserialize<HostState>(File.ReadAllText(HostFile)) : null; }
        catch (IOException) { return null; }
        catch (JsonException) { return null; }
    }

    internal static void LaunchHost()
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("--telegram-host");
        Process.Start(info)?.Dispose();
    }

    internal static async Task RunHost()
    {
        if (await Engine.State() != 4) return;
        var old = ReadHost();
        await StopLegacyTray();
        if (old is { Alive: true, IsHeadless: false })
        {
            for (var attempt = 0; attempt < 20 && old.Alive; attempt++)
                await Task.Delay(150);
        }
        using var mutex = new Mutex(true, "Local\\Riftline.Telegram.Host", out var owns);
        if (!owns || await Engine.State() != 4) return;
        using var stopForUpdate = new EventWaitHandle(false, EventResetMode.ManualReset, StopName(Environment.ProcessId));
        var proxy = new TelegramProxy();
        void Write(string message, bool ready = false) => Engine.Write(HostFile,
            JsonSerializer.Serialize(new HostState(Environment.ProcessId, message, ready, DateTimeOffset.UtcNow, Backend)));

        try
        {
            Write("Запуск MTProto…");
            using var cancel = new CancellationTokenSource();
            var start = proxy.Start(cancel.Token);
            while (!start.IsCompleted && !stopForUpdate.WaitOne(0) && await Engine.State() == 4)
                await Task.WhenAny(start, Task.Delay(750));
            if (!start.IsCompleted) cancel.Cancel();
            await start;
            Write("MTProto слушает " + Endpoint, true);
            var misses = 0;
            while (proxy.Running && !stopForUpdate.WaitOne(0) && misses < 2)
            {
                await Task.Delay(800);
                var state = await Engine.State();
                if (state is 0 or 1 or 3) break;
                misses = state == -1 ? misses + 1 : 0;
            }
            var stopped = await Engine.State() is 0 or 1 or 3;
            Write(stopForUpdate.WaitOne(0) ? "MTProto перезапускается после обновления Quantum." :
                stopped ? "MTProto остановлен вместе со службой." : "MTProto завершился. Quantum повторит запуск.");
        }
        catch (OperationCanceledException) { Write("Запуск MTProto отменён вместе с остановкой службы."); }
        catch (Exception ex) { Write(ex.Message); }
        finally { await proxy.Stop(); }
    }

    internal static async Task StopForUpdate(string target)
    {
        var host = ReadHost();
        if (host is not { Alive: true }) return;
        try
        {
            using var process = Process.GetProcessById(host.Pid);
            if (!string.Equals(process.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase)) return;
            using var signal = EventWaitHandle.OpenExisting(StopName(host.Pid));
            signal.Set();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (ArgumentException) { }
    }

    private static string StopName(int pid) => "Local\\Quantum.Telegram.Update." + pid;

    internal static string ActiveLink()
    {
        if (ReadHost() is not { Alive: true, Ready: true, IsHeadless: true })
            throw new InvalidOperationException("Включите службу Quantum и дождитесь запуска MTProto.");
        return BuildLink(LoadSecret());
    }

    internal async Task Start(CancellationToken cancellation = default)
    {
        if (Running) return;
        process?.Dispose();
        process = null;
        if (PortOccupied())
            throw new InvalidOperationException($"Порт {Endpoint} уже занят. Закройте другой локальный прокси.");

        Directory.CreateDirectory(Folder);
        await EnsureEmbeddedCore(cancellation);

        secret ??= LoadSecret();
        Directory.CreateDirectory(ConfigFolder);
        Engine.Write(Config, JsonSerializer.Serialize(new { secret }));

        cancellation.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = Folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add(Config);
        process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить TG WS Proxy.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (!timeout.IsCancellationRequested)
            {
                if (!Running) break;
                using var client = new TcpClient();
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, Port, timeout.Token);
                    return;
                }
                catch (SocketException) { }
                await Task.Delay(350, timeout.Token);
            }
        }
        catch (OperationCanceledException) { }
        await Stop();
        cancellation.ThrowIfCancellationRequested();
        throw new InvalidOperationException("TG WS Proxy не открыл локальный порт. Проверьте другой запущенный экземпляр.");
    }

    internal async Task Stop()
    {
        var running = process;
        if (running is null) return;
        if (!running.HasExited)
        {
            try { running.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (running.HasExited) { }
            await running.WaitForExitAsync();
        }
        running.Dispose();
        process = null;
    }

    private static string BuildLink(string key) => $"tg://proxy?server=127.0.0.1&port={Port}&secret=dd{key}";

    private static async Task EnsureEmbeddedCore(CancellationToken cancellation)
    {
        await using var bundled = Assembly.GetExecutingAssembly().GetManifestResourceStream("Quantum.TelegramCore.exe")
            ?? throw new InvalidDataException("В сборке Quantum отсутствует ядро MTProto.");
        using var buffer = new MemoryStream();
        await bundled.CopyToAsync(buffer, cancellation);
        var image = buffer.ToArray();
        if (File.Exists(Executable))
        {
            await using var current = File.OpenRead(Executable);
            if (current.Length == image.Length &&
                (await SHA256.HashDataAsync(current, cancellation)).SequenceEqual(SHA256.HashData(image))) return;
        }
        var temp = Executable + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, image, cancellation);
            File.Move(temp, Executable, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static async Task StopLegacyTray()
    {
        var legacy = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(LegacyExecutable));
        try
        {
            foreach (var candidate in legacy.OrderBy(p => p.Id))
            {
                if (candidate.HasExited ||
                    !string.Equals(candidate.MainModule?.FileName, LegacyExecutable, StringComparison.OrdinalIgnoreCase))
                    continue;
                try { candidate.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (candidate.HasExited) { }
                await candidate.WaitForExitAsync();
            }
        }
        finally { foreach (var candidate in legacy) candidate.Dispose(); }
    }

    private static string LoadSecret()
    {
        if (File.Exists(Config))
        {
            using var config = JsonDocument.Parse(File.ReadAllText(Config));
            if (config.RootElement.TryGetProperty("secret", out var item) &&
                item.GetString() is { Length: 32 } existing && existing.All(Uri.IsHexDigit))
                return existing;
        }
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    private static bool PortOccupied()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        try { socket.Bind(new IPEndPoint(IPAddress.Loopback, Port)); return false; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse ||
                                         ex.SocketErrorCode == SocketError.AccessDenied) { return true; }
    }
}
