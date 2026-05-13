using Xabe.FFmpeg;
using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services;

public class FfmpegAudioEditor : IAudioEditor
{
    public FfmpegAudioEditor()
    {
        // Указываем путь к папке, где лежат скачанные исполняемые файлы ffmpeg.exe
        // Для собеседования можно упомянуть, что в реальном (Production) коде 
        // этот путь лучше брать из конфигурации (appsettings.json), используя IConfiguration.
        // Если мы разрабатываем на Windows, указываем путь.
        // На Linux (в Docker) ffmpeg будет в системном PATH, ничего указывать не нужно.
        if (OperatingSystem.IsWindows())
        {
            FFmpeg.SetExecutablesPath(@"C:\ffmpeg\bin");
        }
    }

    public async Task<string> TrimAudioAsync(string inputPath, string outputPath, TimeSpan startTime, TimeSpan endTime)
    {
        // FFmpeg для обрезки обычно требует указать не время конца, а длительность (duration)
        var duration = endTime - startTime;

        // Строим команду с помощью удобного билдера Xabe.FFmpeg
        var conversion = await FFmpeg.Conversions.FromSnippet.Split(inputPath, outputPath, startTime, duration);

        // Запускаем процесс асинхронно
        await conversion.Start();

        return outputPath;
    }
}