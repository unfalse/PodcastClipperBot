using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace PodcastClipperBot.Services;

/// <summary>
/// Разбирает сообщения пользователя в команду на обрезку подкаста.
///
/// Поддерживаемые формы (аргументы: ссылка, необязательный номер эпизода, начало, конец):
///   /clip <аргументы>
///   <аргументы> без /clip, если строка начинается со ссылки
///   многострочное сообщение, где ссылка стоит на отдельной строке, — например,
///   «Поделиться» из приложения Podcast Addict: название эпизода первой строкой,
///   затем «https://podcastaddict.com/... via @PodcastAddict».
/// </summary>
public static class ClipCommandParser
{
    private const string CommandPrefix = "/clip";

    // Подпись, которую приложение Podcast Addict добавляет к ссылке при «Поделиться».
    private static readonly Regex ShareAttribution = new(@"\bvia\s+@\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Выделяет из сообщения аргументы команды: первую строку, которая начинается с /clip
    /// или со ссылки. Возвращает null, если сообщение не похоже на команду.
    /// </summary>
    public static string? FindArguments(string messageText)
    {
        foreach (var rawLine in messageText.Split('\n'))
        {
            // Убираем подпись «via @PodcastAddict», чтобы остались только ссылка и аргументы.
            var line = ShareAttribution.Replace(rawLine.Trim(), string.Empty).Trim();

            if (line.StartsWith(CommandPrefix, StringComparison.Ordinal))
                return line[CommandPrefix.Length..].Trim();

            if (IsLink(line))
                return line;
        }

        return null;
    }

    /// <summary>
    /// Разбирает аргументы команды: ссылку, необязательный номер эпизода, начало и конец отрывка.
    /// При ошибке возвращает false и записывает в error текст для пользователя.
    /// </summary>
    public static bool TryParse(string arguments, [NotNullWhen(true)] out ClipCommand? command, out string error)
    {
        command = null;
        error = string.Empty;

        var parts = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Две равноправные формы:
        //   <ссылка> <номер эпизода> <начало> <конец> — ссылка на подкаст/ленту целиком
        //   <ссылка> <начало> <конец>                 — ссылка уже указывает на конкретный выпуск.
        // Знание о том, нужна ли ссылке нумерация эпизодов, живет в парсерах, а не здесь:
        // здесь допускаются оба варианта, а парсер по ссылке сам решит и при необходимости
        // вернет понятную ошибку (как RssPodcastParser для ленты без номера).
        if (parts.Length is not (3 or 4))
        {
            error = $"ожидается 3 или 4 аргумента, получено {parts.Length}.";
            return false;
        }

        // Время — всегда два последних аргумента; всё между ссылкой и временем — номер эпизода.
        var timeStartIndex = parts.Length - 2;

        int? episodeNumber = null;
        if (parts.Length == 4)
        {
            if (!int.TryParse(parts[1], out var episode) || episode < 0)
            {
                error = $"номер эпизода должен быть целым неотрицательным числом, получено \"{parts[1]}\".";
                return false;
            }

            episodeNumber = episode;
        }

        var startTimeText = parts[timeStartIndex];
        var endTimeText = parts[timeStartIndex + 1];

        if (!TimeSpan.TryParse(startTimeText, out var start))
        {
            error = $"неверный формат времени начала \"{startTimeText}\". Используйте ЧЧ:ММ:СС.";
            return false;
        }

        if (!TimeSpan.TryParse(endTimeText, out var end))
        {
            error = $"неверный формат времени конца \"{endTimeText}\". Используйте ЧЧ:ММ:СС.";
            return false;
        }

        if (end <= start)
        {
            error = $"время конца ({endTimeText}) должно быть больше времени начала ({startTimeText}).";
            return false;
        }

        command = new ClipCommand(parts[0], episodeNumber, start, end);
        return true;
    }

    private static bool IsLink(string line)
        => line.StartsWith("http://", StringComparison.Ordinal) || line.StartsWith("https://", StringComparison.Ordinal);
}
