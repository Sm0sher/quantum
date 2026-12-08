using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace ZapretDesktop;

internal static class ProfileBenchmark
{
    internal const int Rounds = 3;
    internal sealed record Score(string Profile, int YouTube, int Discord, long? Median, long? Worst, string? Error = null)
    {
        internal int Minimum => Math.Min(YouTube, Discord);
        internal int Total => YouTube + Discord;
    }

    internal sealed record Result(string? Profile, string Reason, Score[] Scores);
    internal sealed record Sample(long? Millis, string? Error = null);

    internal static async Task<Score> Measure(string profile)
    {
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 128 * 1024 };

        var youtube = new List<long>();
        var discord = new List<long>();
        var videoErrors = new List<string>();
        var discordErrors = new List<string>();
        for (var round = 0; round < Rounds; round++)
        {
            var pair = await Task.WhenAll(Probe(client, false), Probe(client, true));
            if (pair[0].Millis is long video) youtube.Add(video);
            else videoErrors.Add(pair[0].Error!);
            if (pair[1].Millis is long gateway) discord.Add(gateway);
            else discordErrors.Add(pair[1].Error!);
        }
        var comparable = youtube.Count > 0 && discord.Count > 0;
        var errors = new[] { Summary("YouTube", videoErrors), Summary("Discord", discordErrors) }
            .OfType<string>().ToArray();
        return new Score(profile, youtube.Count, discord.Count,
            comparable ? (Median(youtube) + Median(discord)) / 2 : null,
            comparable ? Math.Max(youtube.Max(), discord.Max()) : null,
            errors.Length == 0 ? null : string.Join(" · ", errors));
    }

    private static string? Summary(string service, List<string> errors) => errors.Count == 0 ? null :
        $"{service}: " + string.Join(", ", errors.GroupBy(error => error).Select(group => $"{group.Key} ×{group.Count()}"));

    private static long Median(List<long> samples)
    {
        samples.Sort();
        return (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
    }

    private static async Task<Sample> Probe(HttpClient client, bool discord)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Engine.Sites[discord ? 1 : 0].Url);
        request.Headers.ConnectionClose = true;
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request);
            if (!discord)
                return response.StatusCode == HttpStatusCode.NoContent
                    ? new Sample(watch.ElapsedMilliseconds) : new Sample(null, $"HTTP {(int)response.StatusCode}, ожидался 204");
            if (response.StatusCode != HttpStatusCode.OK) return new Sample(null, $"HTTP {(int)response.StatusCode}");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String &&
                   Uri.TryCreate(url.GetString(), UriKind.Absolute, out var gateway) && gateway.Scheme == "wss" &&
                   gateway.Host.EndsWith(".discord.gg", StringComparison.OrdinalIgnoreCase)
                ? new Sample(watch.ElapsedMilliseconds) : new Sample(null, "неожиданный ответ шлюза");
        }
        catch (TaskCanceledException) { return new Sample(null, "тайм-аут 6 с"); }
        catch (JsonException) { return new Sample(null, "ответ шлюза не похож на JSON"); }
        catch (HttpRequestException ex)
        {
            return new Sample(null, ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "ошибка DNS",
                HttpRequestError.SecureConnectionError => "ошибка TLS",
                HttpRequestError.ConnectionError => "не удалось соединиться",
                _ => "ошибка HTTP: " + ex.HttpRequestError
            });
        }
    }

    internal static Result Select(IEnumerable<Score> scores, string current)
    {
        var ordered = scores.OrderByDescending(x => x.Minimum).ThenByDescending(x => x.Total)
            .ThenBy(x => x.Median ?? long.MaxValue).ThenBy(x => x.Worst ?? long.MaxValue)
            .ThenBy(x => x.Profile, StringComparer.OrdinalIgnoreCase).ToArray();
        var best = ordered.FirstOrDefault(x => x.Minimum >= 2 && x.Median.HasValue);
        if (best is null) return new Result(null, "Ни один профиль не прошёл хотя бы две проверки каждого сервиса.", ordered);

        var active = ordered.FirstOrDefault(x => x.Profile.Equals(current, StringComparison.OrdinalIgnoreCase));
        if (active == best)
            return new Result(best.Profile, "Текущий профиль показал лучший результат.", ordered);
        if (active is { Median: long currentMedian } && active.Minimum == best.Minimum && active.Total == best.Total &&
            currentMedian - best.Median.GetValueOrDefault() < Math.Max(20, currentMedian / 10) &&
            active.Worst.GetValueOrDefault() - best.Worst.GetValueOrDefault() < Math.Max(40, active.Worst.GetValueOrDefault() / 5))
            return new Result(active.Profile, "Текущий профиль сохранён: преимущество по задержке в пределах разброса.", ordered);
        return new Result(best.Profile, "Выбран профиль с лучшей доступностью и задержкой.", ordered);
    }
}
