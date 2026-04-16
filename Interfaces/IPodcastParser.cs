namespace PodcastClipperBot.Interfaces
{
    public interface IPodcastParser
    {
        // Возвращает прямую ссылку на mp3-файл по URL подкаста и номеру эпизода
        Task<string> GetEpisodeUrlAsync(string rssUrl, int episodeNumber);
    }
}
