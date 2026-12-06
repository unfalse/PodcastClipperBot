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
    // поэтому представляемся обычным Chrome. Проверено экспериментально:
    // .NET 8 в Linux-контейнере с этим UA проходит без челленджа.
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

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

        // 1. Скачиваем HTML страницы эпизода
        using var client = CreateHttpClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, rssUrl);
        request.Headers.UserAgent.ParseAdd(UserAgent);

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request);
        }
        catch (HttpRequestException ex)
        {
            throw new Exception(
                $"Не удалось открыть страницу podcastaddict.com: {ex.Message}. " +
                "Если задана настройка PodcastProxy — проверьте, что прокси запущен и доступен.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new Exception(
                    $"Не удалось скачать страницу podcastaddict.com: HTTP {(int)response.StatusCode} ({response.StatusCode}).");
            }

            var html = await response.Content.ReadAsStringAsync();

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
    }

    /// <summary>
    /// Клиент для скачивания страницы. Если задана настройка PodcastProxy
    /// (например, HTTP-прокси, адрес которого передан через PODCAST_PROXY),
    /// ходим через него: podcastaddict.com напрямую доступен не из всех сетей.
    /// </summary>
    private HttpClient CreateHttpClient()
    {
        var proxyUrl = _configuration["PodcastProxy"];
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            var handler = new HttpClientHandler { Proxy = new WebProxy(proxyUrl), UseProxy = true };
            return new HttpClient(handler);
        }

        return _httpClientFactory.CreateClient();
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
