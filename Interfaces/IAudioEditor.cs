namespace PodcastClipperBot.Interfaces;

public interface IAudioEditor
{
    // Обрезает аудио и возвращает путь к итоговому файлу
    Task<string> TrimAudioAsync(string inputPath, string outputPath, TimeSpan startTime, TimeSpan endTime);
}