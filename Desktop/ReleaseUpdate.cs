using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ZapretDesktop;

internal sealed class ReleaseUpdate
{
    private const string Repository = "Flowseal/zapret-discord-youtube";
    private const string Manifest = ".zapret-release-files.json";
    private const int MaxDownload = 64 * 1024 * 1024;
    private const long MaxExtracted = 256L * 1024 * 1024;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly string root;
    private readonly string transaction;
    private string Journal => Path.Combine(transaction, "journal.json");
    private string Payload => Path.Combine(transaction, "payload");
    private string Backup => Path.Combine(transaction, "backup");
    internal bool Pending => File.Exists(Journal);
    internal record Release(Version Version, Uri Archive, string Digest, long Size);
    private record Change(string Name, bool Old, bool New);

    internal ReleaseUpdate(string root)
    {
        this.root = Path.GetFullPath(root);
        transaction = Path.Combine(this.root, ".zapret-update");
    }

    internal Version Installed => ReadVersion(Path.Combine(root, "service.bat"));

    private static Version ReadVersion(string path)
    {
        var text = File.ReadAllText(path);
        var match = Regex.Match(text, @"(?im)^\s*set\s+""?LOCAL_VERSION=([\d.]+)");
        return Version.TryParse(match.Groups[1].Value, out var version) ? version :
            throw new InvalidDataException("В пакете Zapret отсутствует корректный номер версии.");
    }

    private static HttpClient Client(int seconds, long maxSize)
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(seconds),
            MaxResponseContentBufferSize = maxSize
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ZapretDesktop/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    internal async Task<Release?> Latest()
    {
        using var client = Client(20, 2 * 1024 * 1024);
        using var json = JsonDocument.Parse(await client.GetStringAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest"));
        return ParseLatest(json.RootElement, Installed);
    }

    internal static Release? ParseLatest(JsonElement data, Version installed)
    {
        var tag = data.GetProperty("tag_name").GetString() ?? "";
        if (data.GetProperty("draft").GetBoolean() || data.GetProperty("prerelease").GetBoolean())
            return null;
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version))
            throw new InvalidDataException("Тег последнего релиза Zapret не содержит номер версии.");
        if (version <= installed) return null;

        var expectedName = $"zapret-discord-youtube-{tag.TrimStart('v', 'V')}.zip";
        foreach (var asset in data.GetProperty("assets").EnumerateArray())
        {
            if (!Paths.Equals(asset.GetProperty("name").GetString(), expectedName)) continue;
            var url = asset.GetProperty("browser_download_url").GetString();
            var digest = asset.GetProperty("digest").GetString() ?? "";
            var size = asset.GetProperty("size").GetInt64();
            var expectedUrl = $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{expectedName}";
            if (url == expectedUrl && Regex.IsMatch(digest, "\\Asha256:[0-9a-fA-F]{64}\\z") && size is > 0 and <= MaxDownload)
                return new Release(version, new Uri(url), digest[7..], size);
        }
        throw new InvalidDataException("В релизе отсутствует ZIP с проверяемой контрольной суммой.");
    }

    internal async Task Stage(Release release)
    {
        using var client = Client(120, MaxDownload);
        var bytes = await client.GetByteArrayAsync(release.Archive);
        if (bytes.LongLength != release.Size ||
            !Paths.Equals(Convert.ToHexString(SHA256.HashData(bytes)), release.Digest))
            throw new InvalidDataException("Скачанный ZIP не совпадает с контрольной суммой релиза.");
        StageVerified(bytes, release.Version);
    }

    internal void StageVerified(byte[] bytes, Version version)
    {
        CheckLinks(transaction);
        if (Pending) throw new InvalidOperationException("Сначала восстановите незавершённое обновление.");
        Discard();
        Directory.CreateDirectory(Payload);
        try
        {
            var files = new HashSet<string>(Paths);
            long total = 0;
            using var zip = new ZipArchive(new MemoryStream(bytes, writable: false));
            var prefix = zip.Entries.Any(e => Paths.Equals(e.FullName, "service.bat"))
                ? "" : $"zapret-discord-youtube-{version}/";
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("ZIP содержит файлы вне каталога поставки.");
                var name = entry.FullName[prefix.Length..];
                if (name.Length == 0) continue;
                var directory = name.EndsWith('/');
                var path = name.TrimEnd('/');
                ValidatePath(path);
                if (directory) continue;
                if (!Managed(path))
                    throw new InvalidDataException($"Неизвестный файл в ZIP релиза · {path}");
                if (!files.Add(path))
                    throw new InvalidDataException($"Повторяющийся файл в ZIP релиза · {path}");
                total = checked(total + entry.Length);
                if (total > MaxExtracted || files.Count > 10_000)
                    throw new InvalidDataException("Содержимое ZIP превышает допустимый размер.");
                if (Preserve(path) && File.Exists(At(root, path))) continue;
                var destination = At(Payload, path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination);
            }
            if (!files.Contains("bin/winws2.exe") || !files.Contains("general.bat") ||
                !files.Contains("service.bat") || ReadVersion(At(Payload, "service.bat")) != version ||
                new FileInfo(At(Payload, "bin/winws2.exe")).Length == 0)
                throw new InvalidDataException("ZIP не содержит полную поставку Zapret указанной версии.");
            Engine.Write(At(Payload, Manifest), JsonSerializer.Serialize(files.Where(name => !Preserve(name))));
        }
        catch
        {
            Discard();
            throw;
        }
    }

    internal void Install()
    {
        CheckLinks(transaction);
        var sources = Directory.EnumerateFiles(Payload, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(Payload, path).Replace('\\', '/')).ToHashSet(Paths);
        var oldManifest = At(root, Manifest);
        CheckLinks(oldManifest);
        var previouslyManaged = File.Exists(oldManifest)
            ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(oldManifest)) ?? [] : [];
        var plan = sources.Concat(previouslyManaged.Where(name => Managed(name) && !Preserve(name)))
            .Distinct(Paths).OrderBy(name => Paths.Equals(name, "service.bat") ? 1 : 0)
            .Select(name =>
            {
                var destination = At(root, name);
                CheckLinks(destination);
                return new Change(name, File.Exists(destination), sources.Contains(name));
            }).Where(change => change.Old || change.New).ToArray();
        Engine.Write(Journal, JsonSerializer.Serialize(plan));

        foreach (var change in plan)
        {
            var original = At(root, change.Name);
            var fresh = At(Payload, change.Name);
            var saved = At(Backup, change.Name);
            if (change.Old) Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
            if (change.Old && change.New) File.Replace(fresh, original, saved);
            else if (change.Old) File.Move(original, saved);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(original)!);
                File.Move(fresh, original);
            }
        }
    }

    internal void Restore()
    {
        CheckLinks(transaction);
        if (!Pending) return;
        CheckLinks(Journal);
        var plan = JsonSerializer.Deserialize<Change[]>(File.ReadAllText(Journal)) ??
            throw new InvalidDataException("Журнал обновления повреждён.");
        foreach (var change in plan.Reverse())
        {
            if (change.Name != Manifest && !Managed(change.Name))
                throw new InvalidDataException("Журнал обновления содержит посторонний файл.");
            var original = At(root, change.Name);
            var fresh = At(Payload, change.Name);
            var saved = At(Backup, change.Name);
            CheckLinks(original);
            CheckLinks(fresh);
            CheckLinks(saved);
            if (File.Exists(saved)) File.Move(saved, original, overwrite: true);
            else if (!change.Old && change.New && !File.Exists(fresh)) File.Delete(original);
        }
        Complete();
    }

    internal void Complete()
    {
        File.Delete(Journal);
        try { Discard(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void Discard()
    {
        CheckLinks(transaction);
        if (Directory.Exists(transaction) && !Pending) Directory.Delete(transaction, recursive: true);
    }

    private static void ValidatePath(string name)
    {
        if (name.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("ZIP содержит недопустимый путь.");
    }

    private static string At(string directory, string relative)
    {
        ValidatePath(relative);
        return Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private static bool Managed(string name)
    {
        var path = name.Split('/');
        if (path.Length > 1)
            return new[] { "bin", "lists", "lua", "utils" }.Contains(path[0], Paths);
        return name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) && name.StartsWith("README", StringComparison.OrdinalIgnoreCase) ||
            Paths.Equals(name, "LICENSE") || Paths.Equals(name, "LICENSE.txt");
    }

    private static bool Preserve(string name) =>
        Paths.Equals(name, "lists/ipset-all.txt") ||
        name.StartsWith("lists/", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-user.txt", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("utils/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".enabled", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("general (User - ", StringComparison.OrdinalIgnoreCase);

    private void CheckLinks(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Обновление не может записывать в каталог, перенаправленный ссылкой.");
            }
            if (Paths.Equals(current, root)) return;
        }
        throw new IOException("Путь обновления находится вне каталога Zapret.");
    }
}
