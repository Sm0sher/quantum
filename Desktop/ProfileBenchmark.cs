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

    internal static async Task<Score> Measure(string profile)
    {
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 128 * 1024 };

        var youtube = new List<long>();
        var discord = new List<long>();
        for (var round = 0; round < Rounds; round++)
        {
            var pair = await Task.WhenAll(Probe(client, false), Probe(client, true));
            if (pair[0] is long video) youtube.Add(video);
            if (pair[1] is long gateway) discord.Add(gateway);
        }
        var comparable = youtube.Count > 0 && discord.Count > 0;
        return new Score(profile, youtube.Count, discord.Count,
            comparable ? (Median(youtube) + Median(discord)) / 2 : null,
            comparable ? Math.Max(youtube.Max(), discord.Max()) : null);
    }

    private static long Median(List<long> samples)
    {
        samples.Sort();
        return (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
    }

    private static async Task<long?> Probe(HttpClient client, bool discord)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Engine.Sites[discord ? 1 : 0].Url);
        request.Headers.ConnectionClose = true;
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request);
            if (!discord) return response.StatusCode == HttpStatusCode.NoContent ? watch.ElapsedMilliseconds : null;
            if (response.StatusCode != HttpStatusCode.OK) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String &&
                   Uri.TryCreate(url.GetString(), UriKind.Absolute, out var gateway) && gateway.Scheme == "wss" &&
                   gateway.Host.EndsWith(".discord.gg", StringComparison.OrdinalIgnoreCase) ? watch.ElapsedMilliseconds : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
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
