using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretDesktop;

internal sealed class QuantumUpdate
{
    internal const string Repository = "Sm0sher/quantum";
    internal const string ReleasePage = "https://github.com/" + Repository + "/releases";
    internal static readonly Version Installed = new(typeof(QuantumUpdate).Assembly.GetName().Version!.ToString(3));
    private const string AssetName = "Quantum.exe";
    private const int MaxDownload = 512 * 1024 * 1024;
    private static readonly string StatusPath = Path.Combine(Engine.Data, "quantum-update-status.txt");
    private readonly string target;
    private readonly string staging;

    internal record Release(Version Version, Uri Archive, string Digest, long Size);

    private QuantumUpdate(string target)
    {
        this.target = target;
        staging = Path.Combine(Path.GetDirectoryName(target)!, ".quantum-update");
    }

    internal static async Task<Release?> Latest()
    {
        using var client = Client(TimeSpan.FromSeconds(20));
        using var response = await client.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return ParseLatest(document.RootElement, Installed);
    }

    internal static Release? ParseLatest(JsonElement data, Version installed)
    {
        var tag = data.GetProperty("tag_name").GetString() ?? "";
        if (data.GetProperty("draft").GetBoolean() || data.GetProperty("prerelease").GetBoolean()) return null;
        if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) || version.Build < 0 ||
            version.Revision >= 0 || !string.Equals(tag, $"v{version}", StringComparison.Ordinal))
            throw new InvalidDataException("Тег релиза Quantum должен иметь формат v1.2.3.");
        if (version <= installed) return null;

        foreach (var asset in data.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != AssetName) continue;
            var url = asset.GetProperty("browser_download_url").GetString();
            var digest = asset.GetProperty("digest").GetString() ?? "";
            var size = asset.GetProperty("size").GetInt64();
            if (url == $"{ReleasePage}/download/{tag}/{AssetName}" && size is > 0 and <= MaxDownload &&
                Regex.IsMatch(digest, "\\Asha256:[0-9a-fA-F]{64}\\z"))
                return new Release(version, new Uri(url), digest[7..], size);
        }
        throw new InvalidDataException("В релизе Quantum нет файла Quantum.exe с контрольной суммой SHA-256.");
    }

    internal static async Task Start(Release release, bool hidden)
    {
        var binary = Environment.ProcessPath!;
        if (!Path.GetFileName(binary).Equals(AssetName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Автообновление доступно для сборки Quantum.exe.");
        var update = new QuantumUpdate(binary);
        Directory.CreateDirectory(update.staging);
        if ((File.GetAttributes(update.staging) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка обновления Quantum перенаправлена ссылкой.");
        if (File.Exists(update.FileUnder("previous.exe")))
            throw new IOException("Предыдущая копия Quantum сохранена в папке .quantum-update. Завершите восстановление перед обновлением.");

        var download = update.FileUnder("next.exe");
        await Download(release, download);
        var runner = update.FileUnder("apply.exe");
        File.Copy(binary, runner, overwrite: true);
        Engine.Write(update.FileUnder("release.json"), JsonSerializer.Serialize(release));
        var launch = new ProcessStartInfo(runner) { UseShellExecute = false, CreateNoWindow = true };
        launch.ArgumentList.Add("--apply-quantum-update");
        launch.ArgumentList.Add(Environment.ProcessId.ToString());
        if (hidden) launch.ArgumentList.Add("--start-hidden");
        using var process = Process.Start(launch) ?? throw new InvalidOperationException("Не удалось запустить обновлятор Quantum.");
    }

    private static HttpClient Client(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout, MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Quantum/" + Installed);
        return client;
    }

    private static async Task Download(Release release, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var client = Client(Timeout.InfiniteTimeSpan);
        using var response = await client.GetAsync(release.Archive, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        try
        {
            await using (var output = File.Create(path))
            {
                var buffer = new byte[128 * 1024];
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (output.Length + count > release.Size)
                        throw new InvalidDataException("Файл Quantum больше размера, заявленного в релизе.");
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
            }
            await Verify(release, path);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    internal static async Task Verify(Release release, string path)
    {
        await using var file = File.OpenRead(path);
        if (file.Length != release.Size ||
            !Convert.ToHexString(await SHA256.HashDataAsync(file)).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Размер или SHA-256 файла Quantum не совпадает с релизом.");
        var version = FileVersionInfo.GetVersionInfo(path);
        if (version.ProductName != "Quantum" ||
            new Version(version.FileMajorPart, version.FileMinorPart, version.FileBuildPart) != release.Version)
            throw new InvalidDataException("Метаданные Quantum.exe не совпадают с версией релиза.");
    }

    internal static async Task Apply(int previousPid, bool hidden)
    {
        var runner = Environment.ProcessPath!;
        var folder = Path.GetDirectoryName(runner)!;
        if (!Path.GetFileName(folder).Equals(".quantum-update", StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(runner).Equals("apply.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Неверное расположение обновлятора Quantum.");
        var update = new QuantumUpdate(Path.Combine(Path.GetDirectoryName(folder)!, AssetName));
        try
        {
            try
            {
                using var previous = Process.GetProcessById(previousPid);
                if (!previous.HasExited)
                {
                    try
                    {
                        if (!string.Equals(previous.MainModule?.FileName, update.target, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Обновлятор получил другой процесс.");
                    }
                    catch (InvalidOperationException) when (previous.HasExited) { }
                    if (!previous.WaitForExit(30_000)) throw new InvalidOperationException("Окно Quantum не завершилось.");
                }
            }
            catch (ArgumentException) { }
            var release = JsonSerializer.Deserialize<Release>(File.ReadAllText(update.FileUnder("release.json"))) ??
                throw new InvalidDataException("Отсутствуют метаданные обновления Quantum.");
            if (release.Version <= Installed) throw new InvalidDataException("Версия Quantum уже установлена.");
            await Verify(release, update.FileUnder("next.exe"));
            await TelegramProxy.StopForUpdate(update.target);
            await update.ReplaceAndLaunch(release.Version, hidden);
            Engine.Write(StatusPath, $"Quantum обновлён до {release.Version}.");
        }
        catch (Exception ex)
        {
            Engine.Write(StatusPath, "Обновление Quantum прервано · " + ex.Message);
            if (File.Exists(update.target) && !IsRunning(update.target)) update.Launch(hidden)?.Dispose();
        }
    }

    private async Task ReplaceAndLaunch(Version version, bool hidden)
    {
        var backup = FileUnder("previous.exe");
        var token = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName(token));
        File.Replace(FileUnder("next.exe"), target, backup);
        Process? successor = null;
        try
        {
            successor = Launch(hidden, token) ?? throw new InvalidOperationException("Не удалось запустить новый Quantum.");
            var watch = Stopwatch.StartNew();
            while (!ready.WaitOne(0))
            {
                if (successor.HasExited || watch.Elapsed > TimeSpan.FromSeconds(25))
                    throw new InvalidOperationException($"Quantum {version} не подтвердил запуск.");
                await Task.Delay(150);
            }
        }
        catch
        {
            if (successor is { HasExited: false })
            {
                try { successor.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (successor.HasExited) { }
                await successor.WaitForExitAsync();
            }
            await TelegramProxy.StopForUpdate(target);
            File.Replace(backup, target, null);
            throw;
        }
        finally { successor?.Dispose(); }
        try { File.Delete(backup); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private Process? Launch(bool hidden, string? token = null)
    {
        var launch = new ProcessStartInfo(target) { UseShellExecute = false };
        if (token is not null) { launch.ArgumentList.Add("--quantum-update-ready"); launch.ArgumentList.Add(token); }
        if (hidden) launch.ArgumentList.Add("--start-hidden");
        return Process.Start(launch);
    }

    private static bool IsRunning(string path)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        try
        {
            foreach (var process in processes)
            {
                try { if (string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) return true; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            return false;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static string? ReadStatus()
    {
        try
        {
            if (!File.Exists(StatusPath)) return null;
            var text = File.ReadAllText(StatusPath);
            File.Delete(StatusPath);
            return text;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static void MarkReady(string[] args)
    {
        var index = Array.IndexOf(args, "--quantum-update-ready");
        if (index < 0 || index + 1 >= args.Length || !Guid.TryParseExact(args[index + 1], "N", out _)) return;
        try { using var signal = EventWaitHandle.OpenExisting(ReadyName(args[index + 1])); signal.Set(); }
        catch (WaitHandleCannotBeOpenedException) { }
    }

    private static string ReadyName(string token) => "Local\\Quantum.Update.Ready." + token;
    private string FileUnder(string file) => Path.Combine(staging, file);
}
