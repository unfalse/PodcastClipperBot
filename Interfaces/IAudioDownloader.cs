namespace PodcastClipperBot.Interfaces;

public interface IAudioDownloader
{
    // Скачивает файл и возвращает путь к сохраненному файлу на диске
    Task<string> DownloadAudioAsync(string audioUrl, string destinationPath);
}