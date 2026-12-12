using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretDesktop;

internal static class ProfileBenchmark
{
    internal const int Rounds = 3;
    private const string Thumbnail = "https://i.ytimg.com/vi/jNQXAC9IVRw/hqdefault.jpg";
    internal sealed record Score(string Profile, int YouTube, int Thumbnails, int Discord, long? Median, long? Worst, string? Error = null)
    {
        internal int Minimum => Math.Min(Math.Min(YouTube, Thumbnails), Discord);
        internal int Total => YouTube + Thumbnails + Discord;
    }

    internal sealed record Result(string? Profile, string Reason, Score[] Scores);
    internal sealed record Update(string Profile, int Index, int Count, string? Detail = null);
    private enum Target { YouTube, Thumbnail, Discord }
    private sealed record Sample(Target Target, long? Millis, string Status);

    internal static async Task<Score> Measure(string profile, Func<string, Task> report, int rounds = Rounds)
    {
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 128 * 1024 };

        var targets = new[]
        {
            (Target.YouTube, "YouTube", Engine.Sites[0].Url),
            (Target.Thumbnail, "Превью", Thumbnail),
            (Target.Discord, "Discord", Engine.Sites[1].Url)
        };
        var samples = new List<Sample>();
        for (var round = 1; round <= rounds; round++)
        {
            // ICMP is diagnostic. A host may decline ping and still serve HTTPS.
            var pings = targets.Select(target => PingHost(new Uri(target.Item3).Host)).ToArray();
            var pending = targets.Select(target => Probe(client, target.Item1, target.Item3)).ToList();
            while (pending.Count != 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var sample = await finished;
                samples.Add(sample);
                var index = (int)sample.Target;
                var time = sample.Millis is long ms ? $" · {ms} мс" : "";
                var attempt = rounds > 1 ? $"{round}/{rounds} " : "";
                await report($"{attempt}{targets[index].Item2} · {sample.Status}{time} · ping {await pings[index]}");
            }
        }
        var timings = targets.Select(target => samples.Where(sample => sample.Target == target.Item1)
            .Select(sample => sample.Millis).OfType<long>().ToList()).ToArray();
        var comparable = timings.All(values => values.Count > 0);
        var errors = targets.Select(target => Summary(target.Item2, samples.Where(sample =>
            sample.Target == target.Item1 && sample.Millis is null).Select(sample => sample.Status).ToList()))
            .OfType<string>().ToArray();
        return new Score(profile, timings[0].Count, timings[1].Count, timings[2].Count,
            comparable ? timings.Sum(Median) / timings.Length : null,
            comparable ? timings.Max(values => values.Max()) : null,
            errors.Length == 0 ? null : string.Join(" · ", errors));
    }

    private static async Task<string> PingHost(string host)
    {
        using var ping = new Ping();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var reply = await ping.SendPingAsync(host, TimeSpan.FromMilliseconds(1500),
                cancellationToken: deadline.Token);
            return reply.Status == IPStatus.Success ? $"{reply.RoundtripTime} мс" : "нет ответа";
        }
        catch (Exception ex) when (ex is PingException or OperationCanceledException)
        {
            return "нет ответа";
        }
    }

    private static string? Summary(string service, List<string> errors) => errors.Count == 0 ? null :
        $"{service}: " + string.Join(", ", errors.GroupBy(error => error).Select(group => $"{group.Key} ×{group.Count()}"));

    private static long Median(List<long> samples)
    {
        samples.Sort();
        return (samples[(samples.Count - 1) / 2] + samples[samples.Count / 2]) / 2;
    }

    private static async Task<Sample> Probe(HttpClient client, Target target, string address)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.ConnectionClose = true;
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request);
            var status = $"HTTP {(int)response.StatusCode}";
            if (target == Target.YouTube)
                return response.StatusCode == HttpStatusCode.NoContent
                    ? new Sample(target, watch.ElapsedMilliseconds, status) : new Sample(target, null, status + ", ожидался 204");
            if (response.StatusCode != HttpStatusCode.OK) return new Sample(target, null, status);
            if (target == Target.Thumbnail)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync();
                return response.Content.Headers.ContentType?.MediaType == "image/jpeg" &&
                       bytes.Length > 4 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[^2] == 0xff && bytes[^1] == 0xd9
                    ? new Sample(target, watch.ElapsedMilliseconds, status)
                    : new Sample(target, null, status + ", нет JPEG");
            }
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String &&
                   Uri.TryCreate(url.GetString(), UriKind.Absolute, out var gateway) && gateway.Scheme == "wss" &&
                   gateway.Host.EndsWith(".discord.gg", StringComparison.OrdinalIgnoreCase)
                ? new Sample(target, watch.ElapsedMilliseconds, status) : new Sample(target, null, "неожиданный ответ шлюза");
        }
        catch (TaskCanceledException) { return new Sample(target, null, "тайм-аут 6 с"); }
        catch (JsonException) { return new Sample(target, null, "ответ шлюза не похож на JSON"); }
        catch (HttpRequestException ex)
        {
            return new Sample(target, null, ex.HttpRequestError switch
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
        if (best is null) return new Result(null, "Ни один профиль не прошёл хотя бы две проверки страницы YouTube, превью и Discord.", ordered);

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
