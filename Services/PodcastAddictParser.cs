using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services;

/// <summary>
/// Парсер для страниц эпизодов Podcast Addict — ссылок вида
/// https://podcastaddict.com/{подкаст}/episode/{id} или коротких https://podcastaddict.com/episode/{id}.
/// Скачивает HTML страницы эпизода и возвращает прямой адрес аудиофайла.
/// </summary>
public class PodcastAddictParser : IPodcastParser
{
    // Обе формы ссылок на эпизод: с слагом подкаста и без него.
    // Слаг — необязательный сегмент: https://podcastaddict.com/[{подкаст}/]episode/{id}
    private static readonly Regex UrlPattern = new(
        @"^https?://(?:www\.)?podcastaddict\.com/(?:[^/\s]+/)?episode/[^/\s]+/?$",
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

    // Таймаут на загрузку HTML-страницы: страница маленькая и обычно грузится за пару секунд,
    // а при неработающем прокси или блокировке хотим быстро перейти к запасной стратегии (curl),
    // а не держать пользователя в ожидании.
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(15);

    // Лимит на один запрос страницы через curl: страница маленькая, дольше ждать бессмысленно.
    private const int CurlMaxTimeSeconds = 20;

    // Клиенты запасной стратегии, в порядке попытки. curl_safari15_3 — curl-impersonate
    // с TLS-отпечатком Safari; он сам передаёт согласованную с отпечатком строку заголовков
    // браузера, поэтому свой User-Agent для него не задаём. Системный curl имеет собственный
    // отпечаток, который Cloudflare обычно не пропускает, — он остаётся последним вариантом
    // (например, curl.exe на Windows, где curl-impersonate нет).
    private static readonly (string Exe, bool SendsOwnBrowserHeaders)[] CurlClients =
    {
        ("curl_safari15_3", SendsOwnBrowserHeaders: true),
        ("curl", SendsOwnBrowserHeaders: false),
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PodcastAddictParser> _logger;

    // Внедряем фабрику через конструктор (как и в RssPodcastParser)
    public PodcastAddictParser(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<PodcastAddictParser> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>
    /// Возвращает true, если ссылка — страница эпизода на podcastaddict.com
    /// (формат https://podcastaddict.com/{подкаст}/episode/{id} или https://podcastaddict.com/episode/{id}).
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
                "Ожидается страница эпизода: https://podcastaddict.com/episode/{id}");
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
                return audioUrl;
        }

        // 3. Последняя надежда: любая ссылка на аудиофайл в тексте страницы
        var fallback = Regex.Match(html, FallbackAudioUrlPattern, RegexOptions.IgnoreCase);
        if (fallback.Success)
            return fallback.Value;

        throw new Exception("В HTML страницы podcastaddict.com не удалось найти ссылку на аудиофайл.");
    }

    /// <summary>
    /// Скачивает HTML страницы эпизода. Cloudflare на podcastaddict.com фильтрует клиентов
    /// по TLS-отпечатку (ClientHello): обычным HttpClient и системному curl он отвечает
    /// 403 (challenge-страница), а curl-impersonate с отпечатком Safari (curl_safari15_3) пропускает.
    /// Поэтому пробуем по очереди две стратегии:
    ///   1) HttpClient (через PodcastProxy, если задан) — он быстрее и иногда проходит;
    ///   2) при 403/429 (Cloudflare-challenge), сетевой ошибке или таймауте — curl:
    ///      сначала curl_safari15_3, затем системный curl; каждый — через прокси и напрямую.
    /// </summary>
    private async Task<string> FetchHtmlAsync(string rssUrl)
    {
        var proxyUrl = _configuration["PodcastProxy"];

        // --- Стратегия 1: HttpClient ---
        string httpClientFailure;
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

            httpClientFailure = $"HTTP {(int)response.StatusCode} ({response.StatusCode})";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Сеть, прокси или таймаут не дали HttpClient-у получить ответ —
            // тоже пробуем curl (он ходит иначе и может пройти).
            // Таймаут HttpClient выбрасывает именно TaskCanceledException, поэтому его ловим отдельно
            // от HttpRequestException — иначе он пролетит мимо запасной стратегии.
            httpClientFailure = ex is TaskCanceledException ? "превышено время ожидания ответа" : ex.Message;
        }

        _logger.LogWarning(
            "HttpClient не смог скачать страницу podcastaddict.com ({Failure}); пробуем запасную стратегию — curl",
            httpClientFailure);

        // --- Стратегия 2: curl (подробности каждой попытки пишутся в лог) ---
        var html = await TryFetchHtmlViaCurlAsync(rssUrl, proxyUrl);
        if (!string.IsNullOrWhiteSpace(html))
            return html;

        throw new Exception(
            "Не удалось скачать страницу podcastaddict.com: не получилось ни через HttpClient " +
            $"({httpClientFailure}), ни через curl. " +
            "Проверьте, что прокси из настройки PodcastProxy запущен и работает, и повторите попытку.");
    }

    /// <summary>
    /// Запасная стратегия — GET страницы через curl: перебирает клиентов и маршруты до первого
    /// успеха и пишет в лог исход каждой попытки. Возвращает HTML или null, если ни одна
    /// комбинация не получила страницу (curl не установлен, таймаут, ошибка сети, Cloudflare).
    /// </summary>
    private async Task<string?> TryFetchHtmlViaCurlAsync(string rssUrl, string? proxyUrl)
    {
        // Маршруты: сначала через прокси (если настроен), затем напрямую — прокси может быть
        // недоступен, а сайт доступен и без него.
        var routes = string.IsNullOrWhiteSpace(proxyUrl)
            ? new List<(string Name, string? Proxy)> { ("напрямую", null) }
            : new List<(string Name, string? Proxy)> { ("через прокси", proxyUrl), ("напрямую", null) };

        foreach (var client in CurlClients)
        {
            foreach (var (routeName, routeProxy) in routes)
            {
                var process = StartCurl(client, routeProxy, rssUrl);
                if (process is null)
                {
                    // Клиент не установлен — повторять его для остальных маршрутов бессмысленно.
                    _logger.LogInformation("{Curl} не установлен.", client.Exe);
                    break;
                }

                using (process)
                {
                    var (html, failure) = await ReadCurlOutputAsync(process);
                    if (html is not null)
                    {
                        _logger.LogInformation(
                            "Страница podcastaddict.com получена через {Curl} ({Route}).",
                            client.Exe, routeName);
                        return html;
                    }

                    _logger.LogWarning(
                        "{Curl} ({Route}) не смог скачать страницу podcastaddict.com: {Failure}",
                        client.Exe, routeName, failure);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Запускает curl для GET-запроса страницы. Возвращает процесс или null, если клиент
    /// не установлен (curl_safari15_3 есть только в Docker-образе бота).
    /// </summary>
    private static Process? StartCurl((string Exe, bool SendsOwnBrowserHeaders) client, string? proxyUrl, string rssUrl)
    {
        var psi = new ProcessStartInfo
        {
            FileName = client.Exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-sS");
        psi.ArgumentList.Add("-L");
        // Ответ с кодом 4xx/5xx (в том числе Cloudflare-challenge) — это ошибка, а не HTML страницы.
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("--compressed");
        psi.ArgumentList.Add("--max-time");
        psi.ArgumentList.Add(CurlMaxTimeSeconds.ToString());
        if (!client.SendsOwnBrowserHeaders)
        {
            psi.ArgumentList.Add("-A");
            psi.ArgumentList.Add(UserAgent);
        }
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            psi.ArgumentList.Add("--proxy");
            psi.ArgumentList.Add(proxyUrl);
        }
        psi.ArgumentList.Add(rssUrl);

        try
        {
            return Process.Start(psi);
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Дочитывает вывод curl до завершения процесса. Возвращает (HTML, null) при успехе
    /// либо (null, причину): таймаут, ошибка curl или страница Cloudflare-challenge.
    /// </summary>
    private static async Task<(string? Html, string? Failure)> ReadCurlOutputAsync(Process process)
    {
        // Читаем оба потока асинхронно до ожидания выхода, иначе curl может зависнуть на полном буфере.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(CurlMaxTimeSeconds + 5));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            return (null, "превышено время ожидания");
        }

        var html = await stdoutTask;

        if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(html))
        {
            // Страница Cloudflare-challenge — это не страница эпизода.
            if (html.Contains("challenges.cloudflare.com", StringComparison.Ordinal))
                return (null, "Cloudflare-challenge");

            return (html, null);
        }

        // Первая строка stderr объясняет причину: например, "curl: (22) The requested URL returned error: 403".
        var stderr = (await stderrTask).Trim();
        return (null, stderr.Length == 0
            ? $"код завершения {process.ExitCode}"
            : stderr.Split('\n')[0].Trim());
    }

    /// <summary>
    /// Клиент для скачивания страницы. Если задана настройка PodcastProxy
    /// (например, HTTP-прокси, адрес которого передан через PODCAST_PROXY),
    /// ходим через него: podcastaddict.com напрямую доступен не из всех сетей.
    /// </summary>
    // Страница маленькая — долгое ожидание здесь не имеет смысла:
    // при проблемах быстрее перейдем к запасной стратегии (curl).
    private HttpClient CreateHttpClient()
        => OutgoingHttpClient.Create(_httpClientFactory, _configuration["PodcastProxy"], FetchTimeout);
}
