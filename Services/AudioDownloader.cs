using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services;

public class AudioDownloader : IAudioDownloader
{
    private readonly IHttpClientFactory _httpClientFactory;

    public AudioDownloader(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public async Task<string> DownloadAudioAsync(string audioUrl, string destinationPath)
    {
        var client = _httpClientFactory.CreateClient();

        // Выпуски бывают по 200-300 МБ: дефолтных 100 секунд HttpClient.Timeout
        // на медленном канале может не хватить, поэтому ставим щедрый лимит.
        client.Timeout = TimeSpan.FromMinutes(15);

        // СЕКРЕТНОЕ ОРУЖИЕ ДЛЯ СОБЕСЕДОВАНИЯ: HttpCompletionOption.ResponseHeadersRead
        // Мы говорим HttpClient не пытаться загрузить весь 100-мегабайтный файл в оперативную память (RAM) сразу,
        // а вернуть управление, как только будут прочитаны заголовки ответа.
        using var response = await client.GetAsync(audioUrl, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        // Получаем сетевой поток (откуда читаем)
        using var streamToReadFrom = await response.Content.ReadAsStreamAsync();

        // Создаем файловый поток (куда пишем на жесткий диск)
        // Указываем размер буфера (8192 байта) и флаг useAsync: true для неблокирующей записи
        using var streamToWriteTo = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);

        // Асинхронно переливаем данные из сети на диск небольшими порциями (буферами)
        await streamToReadFrom.CopyToAsync(streamToWriteTo);

        return destinationPath;
    }
}