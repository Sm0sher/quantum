using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ZapretDesktop;

internal record Preferences(string Profile = "general.bat", string Proxy = "", string[]? Saved = null,
    bool MinimizeToTray = true);

internal static partial class Engine
{
    internal const string Service = "ZapretDesktop";
    internal const string ReleasePage = "https://github.com/Flowseal/zapret-discord-youtube/releases";
    internal static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapretDesktop");
    internal static readonly (string Name, string Url)[] Sites =
    [
        ("YouTube", "https://www.youtube.com/generate_204"), ("Discord", "https://discord.com/api/v10/gateway")
    ];
    internal static readonly string[] Lists =
    [
        "list-general-user.txt", "list-exclude-user.txt", "ipset-all.txt", "ipset-exclude-user.txt"
    ];

    internal static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "service.bat")) &&
                File.Exists(Path.Combine(dir.FullName, "bin", "winws2.exe")))
                return dir.FullName;
        throw new DirectoryNotFoundException(
            "Не найдена поставка Zapret. Распакуйте portable-архив целиком и запустите Quantum.exe из папки с service.bat и bin\\winws2.exe.");
    }

    internal static string[] Profiles(string root) => Directory.GetFiles(root, "general*.bat")
        .Select(Path.GetFileName).OfType<string>().OrderBy(x => x != "general.bat")
        .ThenBy(x => Regex.Replace(x, @"\d+", m => m.Value.PadLeft(5, '0'))).ToArray();

    internal static async Task<(bool Ok, string Status, long Millis)> Probe(string url, Uri? proxy, int seconds = 9)
    {
        var timer = Stopwatch.StartNew();
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = proxy is not null, Proxy = proxy is null ? null : new WebProxy(proxy),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(seconds) };
        try
        {
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            using var result = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return ((int)result.StatusCode is >= 200 and < 400, $"HTTP {(int)result.StatusCode}", timer.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, ex is TaskCanceledException ? "Истекло время ожидания" : "Ошибка соединения", timer.ElapsedMilliseconds);
        }
    }

    internal static Uri Proxy(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5") || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath.Trim('/').Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port < 1)
            throw new FormatException("Укажите прокси в формате http://сервер:порт, https://сервер:порт или socks5://сервер:порт.");
        return uri;
    }

    internal static void OpenProxyBrowser(Uri url, Uri proxy)
    {
        var edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.LocalApplicationData }
            .Select(x => Path.Combine(Environment.GetFolderPath(x), "Microsoft", "Edge", "Application", "msedge.exe"))
            .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("Требуется Microsoft Edge.");
        var info = new ProcessStartInfo(edge);
        var scope = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(proxy.AbsoluteUri)))[..12];
        info.ArgumentList.Add("--user-data-dir=" + Path.Combine(Data, "Browser", "WebProxy-" + scope));
        info.ArgumentList.Add("--proxy-server=" + proxy.GetLeftPart(UriPartial.Authority));
        info.ArgumentList.Add(url.AbsoluteUri);
        Process.Start(info)?.Dispose();
    }

    internal static Preferences Load()
    {
        var path = Path.Combine(Data, "settings.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) ?? new() : new();
    }

    internal static void Save(Preferences preferences) =>
        Write(Path.Combine(Data, "settings.json"), JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true }));

    internal static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    internal static string ValidateList(string text, bool ip)
    {
        var rows = new System.Collections.Generic.List<string>();
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var number = 0;
        foreach (var source in text.Split('\n'))
        {
            number++;
            var row = source.Trim();
            if (row.Length == 0 || row.StartsWith('#'))
            {
                rows.Add(row);
                continue;
            }
            var parts = row.Split('/');
            if (ip)
            {
                if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address) ||
                    (parts.Length == 2 && (!int.TryParse(parts[1], out var prefix) ||
                     prefix < 0 || prefix > address.GetAddressBytes().Length * 8)))
                    throw new FormatException($"Строка {number} · нужен IP-адрес или адрес с префиксом CIDR.");
            }
            else
            {
                try { row = new System.Globalization.IdnMapping().GetAscii(row.TrimEnd('.')).ToLowerInvariant(); }
                catch (ArgumentException) { throw new FormatException($"Строка {number} · недопустимое имя домена."); }
                if (!row.Contains('.') || Uri.CheckHostName(row) != UriHostNameType.Dns)
                    throw new FormatException($"Строка {number} · укажите домен без протокола и пути.");
            }
            if (seen.Add(row)) rows.Add(row);
        }
        return string.Join("\n", rows).TrimEnd() + "\n";
    }
}
