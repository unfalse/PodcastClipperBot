using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services;

public class PodcastClippingService
{
    private readonly IPodcastParser _parser;
    private readonly IAudioDownloader _downloader;
    private readonly IAudioEditor _editor;

    // Внедрение зависимостей (Dependency Injection) через конструктор
    public PodcastClippingService(
        IPodcastParser parser,
        IAudioDownloader downloader,
        IAudioEditor editor)
    {
        _parser = parser;
        _downloader = downloader;
        _editor = editor;
    }

    public async Task<string> ProcessClipAsync(string rssUrl, int? episodeNumber, TimeSpan start, TimeSpan end)
    {
        // Генерируем пути для временных файлов во временной папке ОС
        string tempInputPath = Path.GetTempFileName();
        string tempOutputPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.mp3");

        try
        {
            // 1. Ищем прямую ссылку на аудио
            var audioUrl = await _parser.GetEpisodeUrlAsync(rssUrl, episodeNumber);

            // 2. Скачиваем полный выпуск
            await _downloader.DownloadAudioAsync(audioUrl, tempInputPath);

            // 3. Вырезаем нужный кусок
            var finalFilePath = await _editor.TrimAudioAsync(tempInputPath, tempOutputPath, start, end);

            // Возвращаем путь к готовому короткому mp3
            return finalFilePath;
        }
        finally
        {
            // БОНУС ДЛЯ СОБЕСЕДОВАНИЯ: Управление ресурсами диска
            // Блок finally выполнится всегда, даже если при скачивании или обрезке вылетит Exception.
            if (File.Exists(tempInputPath))
            {
                File.Delete(tempInputPath);
            }
        }
    }
}