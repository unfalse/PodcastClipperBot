namespace PodcastClipperBot.Interfaces
{
    public interface IPodcastParser
    {
        // Возвращает прямую ссылку на аудиофайл по URL подкаста и — опционально — номеру эпизода.
        // Номер нужен не всем парсерам: ссылка Podcast Addict уже указывает на конкретный выпуск,
        // а для RSS-ленты номер обязателен (RssPodcastParser сам это проверит и объяснит).
        Task<string> GetEpisodeUrlAsync(string rssUrl, int? episodeNumber);
    }
}
