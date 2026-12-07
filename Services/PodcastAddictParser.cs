using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services;

/// <summary>
/// Парсер для ссылок вида https://podcastaddict.com/{подкаст}/episode/{id}.
/// Скачивает HTML страницы эпизода и возвращает прямой адрес аудиофайла.
/// </summary>
public class PodcastAddictParser : IPodcastParser
{
    // Формат ссылки: https://podcastaddict.com/<любое слово или цифры>/episode/<любое слово или цифры>
    private static readonly Regex UrlPattern = new(
        @"^https?://(?:www\.)?podcastaddict\.com/[^/\s]+/episode/[^/\s]+/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Ссылка на аудио встречается в HTML страницы несколько раз:
    // JSON плеера, микроразметка schema.org и тег <audio>.
    // Пробуем шаблоны по очереди — так парсер переживет мелкие изменения верстки сайта.
    private static readonly Regex[] AudioUrlPatterns =
    {
        // 1. JSON плеера: <script id="episode-playlist-current"> {"audioUrl":"..."}
        new(@"""audioUrl""\s*:\s*""(?<url>https?://[^""]+)""", RegexOptions.Compiled),

        // 2. Микроразметка schema.org: "contentUrl":"..."
        new(@"""contentUrl""\s*:\s*""(?<url>https?://[^""]+)""", RegexOptions.Compiled),

        // 3. Тег <audio src="...">
        new(@"<audio[^>]*\bsrc=""(?<url>https?://[^""]+)""", RegexOptions.Compiled | RegexOptions.IgnoreCase),
    };

    // Фолбэк: первый похожий на аудиофайл URL в тексте страницы
    private const string FallbackAudioUrlPattern = @"https?://[^""'\s<>]+\.(?:mp3|m4a|aac)";

    // PodcastAddict (через Cloudflare) отдаёт 403/404 не-браузерным клиентам,
    // поэтому представляемся обычным Chrome.
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // Таймаут на загрузку HTML-страницы: страница маленькая, а при недоступном
    // прокси хотим быстро перейти к следующей стратегии (curl), а не ждать 100 секунд.
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    // Внедряем фабрику через конструктор (как и в RssPodcastParser)
    public PodcastAddictParser(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    /// <summary>
    /// Возвращает true, если ссылка — страница эпизода на podcastaddict.com
    /// (формат https://podcastaddict.com/{подкаст}/episode/{id}).
    /// Используется PodcastParserResolver-ом для выбора парсера.
    /// </summary>
    public static bool CanHandleUrl(string url)
        => !string.IsNullOrWhiteSpace(url) && UrlPattern.IsMatch(url.Trim());

    async Task<string> IPodcastParser.GetEpisodeUrlAsync(string rssUrl, int? episodeNumber)
    {
        // Номер эпизода не нужен в принципе: ссылка Podcast Addict уже указывает
        // на конкретный выпуск, поэтому опциональный параметр просто игнорируется.
        if (!CanHandleUrl(rssUrl))
        {
            throw new InvalidOperationException(
                $"PodcastAddictParser не умеет обрабатывать ссылку '{rssUrl}'. " +
                "Ожидается формат: https://podcastaddict.com/{подкаст}/episode/{id}");
        }

        // 1. Скачиваем HTML страницы эпизода (со стратегиями обхода Cloudflare — см. FetchHtmlAsync)
        var html = await FetchHtmlAsync(rssUrl);

        if (string.IsNullOrWhiteSpace(html))
            throw new Exception("Страница podcastaddict.com вернула пустой ответ.");

        // 2. Ищем прямую ссылку на аудиофайл по цепочке шаблонов (от надежного к простому)
        foreach (var pattern in AudioUrlPatterns)
        {
            var audioUrl = pattern.Match(html).Groups["url"].Value;
            if (!string.IsNullOrWhiteSpace(audioUrl))
                return NormalizeAudioUrl(audioUrl);
        }

        // 3. Последняя надежда: любая ссылка на аудиофайл в тексте страницы
        var fallback = Regex.Match(html, FallbackAudioUrlPattern, RegexOptions.IgnoreCase);
        if (fallback.Success)
            return NormalizeAudioUrl(fallback.Value);

        throw new Exception("В HTML страницы podcastaddict.com не удалось найти ссылку на аудиофайл.");
    }

    /// <summary>
    /// Скачивает HTML страницы эпизода. Cloudflare на podcastaddict.com фильтрует клиентов
    /// по TLS-отпечатку (ClientHello), и «проходимость» зависит от конкретного выхода в сеть:
    /// на одних прокси пускает HttpClient, на других — только curl (и наоборот).
    /// Поэтому пробуем по очереди две стратегии:
    ///   1) HttpClient (через PodcastProxy, если задан);
    ///   2) при 403/429 (Cloudflare-challenge) или сетевой ошибке — системный curl
    ///      с тем же прокси и User-Agent.
    /// </summary>
    private async Task<string> FetchHtmlAsync(string rssUrl)
    {
        var proxyUrl = _configuration["PodcastProxy"];

        // --- Стратегия 1: HttpClient ---
        try
        {
            using var client = CreateHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, rssUrl);
            request.Headers.UserAgent.ParseAdd(UserAgent);

            using var response = await client.SendAsync(request);
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadAsStringAsync();

            // 403/429 — Cloudflare-challenge по TLS-отпечатку: пробуем curl.
            // Любой другой код (404 и т.п.) повторять бессмысленно — сразу ошибка.
            if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            {
                throw new Exception(
                    $"Не удалось скачать страницу podcastaddict.com: HTTP {(int)response.StatusCode} ({response.StatusCode}).");
            }
        }
        catch (HttpRequestException)
        {
            // Сеть или прокси не дали HttpClient-у — тоже пробуем curl (вдруг он ходит иначе).
        }

        // --- Стратегия 2: системный curl ---
        var html = await TryFetchHtmlViaCurlAsync(rssUrl, proxyUrl);
        if (!string.IsNullOrWhiteSpace(html))
            return html;

        throw new Exception(
            "Не удалось скачать страницу podcastaddict.com: Cloudflare не пропустил ни HttpClient, ни curl. " +
            "Если задана настройка PodcastProxy — проверьте, что прокси запущен и доступен.");
    }

    /// <summary>
    /// GET через системный curl с браузерным User-Agent. Возвращает HTML или null,
    /// если curl не установлен, не уложился в таймаут или получил challenge-страницу.
    /// </summary>
    private static async Task<string?> TryFetchHtmlViaCurlAsync(string rssUrl, string? proxyUrl)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "curl",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-sSL");
            psi.ArgumentList.Add("--compressed");
            psi.ArgumentList.Add("--max-time");
            psi.ArgumentList.Add("30");
            psi.ArgumentList.Add("-A");
            psi.ArgumentList.Add(UserAgent);
            if (!string.IsNullOrWhiteSpace(proxyUrl))
            {
                psi.ArgumentList.Add("--proxy");
                psi.ArgumentList.Add(proxyUrl);
            }
            psi.ArgumentList.Add(rssUrl);

            using var process = Process.Start(psi);
            if (process is null)
                return null;

            // Читаем оба потока асинхронно до ожидания выхода, иначе curl может зависнуть на полном буфере.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                return null;
            }

            var html = await stdoutTask;

            // Пустой ответ или страница Cloudflare-challenge — считаем, что curl не прошел.
            if (string.IsNullOrWhiteSpace(html) || html.Contains("challenges.cloudflare.com"))
                return null;

            return html;
        }
        catch
        {
            // curl не установлен или недоступен — фолбэка нет, это допустимая ситуация.
            return null;
        }
    }

    /// <summary>
    /// Клиент для скачивания страницы. Если задана настройка PodcastProxy
    /// (например, HTTP-прокси, адрес которого передан через PODCAST_PROXY),
    /// ходим через него: podcastaddict.com напрямую доступен не из всех сетей.
    /// </summary>
    private HttpClient CreateHttpClient()
    {
        var proxyUrl = _configuration["PodcastProxy"];
        HttpClient client = string.IsNullOrWhiteSpace(proxyUrl)
            ? _httpClientFactory.CreateClient()
            : new HttpClient(new HttpClientHandler { Proxy = new WebProxy(proxyUrl), UseProxy = true });

        // Страница маленькая — долгое ожидание здесь не имеет смысла:
        // при проблемах быстрее перейдем к запасной стратегии (curl).
        client.Timeout = FetchTimeout;

        return client;
    }

    /// <summary>
    /// Страница Podcast Addict отдаёт ссылки хостинга mave.digital через api.mave.digital,
    /// но этот хост из некоторых сетей недоступен (DPI-фильтрация), тогда как сам CDN
    /// (cdn.mave.digital) доступен напрямую и отдаёт тот же файл без подписи из редиректа.
    /// Переписываем api -> cdn, чтобы скачивание шло напрямую с CDN.
    /// </summary>
    private static string NormalizeAudioUrl(string audioUrl)
        => audioUrl.Replace("://api.mave.digital/", "://cdn.mave.digital/", StringComparison.OrdinalIgnoreCase);
}
