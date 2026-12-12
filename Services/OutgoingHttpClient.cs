using System.Net;

namespace PodcastClipperBot.Services;

/// <summary>
/// Создаёт HttpClient для исходящих запросов проекта: напрямую или через HTTP-прокси.
/// </summary>
internal static class OutgoingHttpClient
{
    /// <param name="proxyUrl">Адрес HTTP-прокси; пусто или null — подключаться напрямую.</param>
    /// <param name="timeout">Общий лимит времени на запрос.</param>
    public static HttpClient Create(IHttpClientFactory httpClientFactory, string? proxyUrl, TimeSpan timeout)
    {
        HttpClient client = string.IsNullOrWhiteSpace(proxyUrl)
            ? httpClientFactory.CreateClient()
            : new HttpClient(new HttpClientHandler { Proxy = new WebProxy(proxyUrl), UseProxy = true });

        client.Timeout = timeout;
        return client;
    }
}
