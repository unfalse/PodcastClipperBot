using PodcastClipperBot.Services;
using System.Net;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace PodcastClipperBot;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _serviceProvider;

    public Worker(
        ILogger<Worker> logger,
        IConfiguration configuration,
        IServiceProvider serviceProvider) // Внедряем ServiceProvider, а не сам сервис!
    {
        _logger = logger;
        _configuration = configuration;
        _serviceProvider = serviceProvider;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var token = _configuration["TelegramBotToken"]!;

        // Прокси для доступа к Telegram (например, "http://127.0.0.1:20171").
        // Если настройка TelegramProxy не задана, подключение идёт напрямую.
        HttpClient? httpClient = null;
        var proxyUrl = _configuration["TelegramProxy"];
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            var handler = new HttpClientHandler { Proxy = new WebProxy(proxyUrl), UseProxy = true };
            httpClient = new HttpClient(handler);
            _logger.LogInformation("Подключение к Telegram через прокси {ProxyUrl}", proxyUrl);
        }

        var botClient = httpClient is null
                    ? new TelegramBotClient(token)
                    : new TelegramBotClient(token, httpClient);

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates = Array.Empty<UpdateType>() // Получать все типы обновлений
        };

        botClient.StartReceiving(
            updateHandler: HandleUpdateAsync,
            errorHandler: HandlePollingErrorAsync,
            receiverOptions: receiverOptions,
            cancellationToken: stoppingToken
        );

        _logger.LogInformation("Бот успешно запущен.");

        // Держим Worker запущенным, пока не придет сигнал остановки (Ctrl+C)
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(1000, stoppingToken);
        }
    }

    private const string UsageExample =
        "Формат команды:\n" +
        "/clip <ссылка> <номер эпизода> <начало> <конец>\n" +
        "или /clip <ссылка> <начало> <конец> — если ссылка уже указывает на выпуск\n\n" +
        "Примеры:\n" +
        "/clip https://example.com/feed.xml 5 00:10:00 00:15:00\n" +
        "/clip https://podcastaddict.com/tosibosi-podcast/episode/229191037 00:10:00 00:15:00";

    private async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
    {
        // Нас интересуют только текстовые сообщения
        if (update.Message is not { } message || message.Text is not { } messageText)
            return;

        var chatId = message.Chat.Id;

        // Принимаем как /clip <args>, так и просто <args> без команды
        string? normalizedText = null;
        if (messageText.StartsWith("/clip"))
            normalizedText = messageText;
        else if (messageText.StartsWith("http://") || messageText.StartsWith("https://"))
            normalizedText = "/clip " + messageText;

        if (normalizedText is not null)
        {
            if (!TryParseClipCommand(normalizedText, out var rssUrl, out var episodeNumber, out var start, out var end, out var parseError))
            {
                await botClient.SendMessage(chatId, $"Неверный формат запроса: {parseError}\n\n{UsageExample}", cancellationToken: cancellationToken);
                return;
            }

            await botClient.SendMessage(chatId, "Принято в работу. Скачиваю и обрабатываю...", cancellationToken: cancellationToken);

            try
            {
                // ВАЖНО: Создаем Scope (область видимости) для обработки одного сообщения
                using var scope = _serviceProvider.CreateScope();
                var clippingService = scope.ServiceProvider.GetRequiredService<PodcastClippingService>();

                // Вызываем наше ядро
                var resultFilePath = await clippingService.ProcessClipAsync(rssUrl, episodeNumber, start, end);

                // Отправляем готовый файл пользователю.
                // Имя: с номером выпуска для RSS; просто "clip.mp3" — когда номер не указан.
                await using var fileStream = new FileStream(resultFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var fileName = episodeNumber is null ? "clip.mp3" : $"Episode_{episodeNumber}_clip.mp3";
                var inputFile = InputFile.FromStream(fileStream, fileName);

                await botClient.SendAudio(
                    chatId: chatId,
                    audio: inputFile,
                    caption: "Готово! Ваш отрывок.",
                    cancellationToken: cancellationToken);

                // Чистим итоговый файл с диска после отправки
                System.IO.File.Delete(resultFilePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ошибка при обработке подкаста.");
                await botClient.SendMessage(chatId, $"Произошла ошибка: {ex.Message}", cancellationToken: cancellationToken);
            }
        }
    }

    private static bool TryParseClipCommand(
        string messageText,
        out string rssUrl,
        out int? episodeNumber,
        out TimeSpan start,
        out TimeSpan end,
        out string error)
    {
        rssUrl = string.Empty;
        episodeNumber = null;
        start = TimeSpan.Zero;
        end = TimeSpan.Zero;
        error = string.Empty;

        var parts = messageText.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Две равноправные формы команды:
        //   /clip <ссылка> <номер эпизода> <начало> <конец> — ссылка на подкаст/ленту целиком
        //   /clip <ссылка> <начало> <конец>                 — ссылка уже указывает на конкретный выпуск.
        // Знание о том, нужна ли ссылке нумерация эпизодов, живет в парсерах, а не здесь:
        // Worker просто допускает оба варианта, а парсер по ссылке сам решит и при
        // необходимости вернет понятную ошибку (как RssPodcastParser для ленты без номера).
        int timeStartIndex;
        if (parts.Length == 5)
        {
            rssUrl = parts[1];

            if (!int.TryParse(parts[2], out var episode) || episode < 0)
            {
                error = $"номер эпизода должен быть целым неотрицательным числом, получено \"{parts[2]}\".";
                return false;
            }

            episodeNumber = episode;
            timeStartIndex = 3;
        }
        else if (parts.Length == 4)
        {
            rssUrl = parts[1];
            timeStartIndex = 2;
        }
        else
        {
            error = $"ожидается 3 или 4 аргумента, получено {parts.Length - 1}.";
            return false;
        }

        if (!TimeSpan.TryParse(parts[timeStartIndex], out start))
        {
            error = $"неверный формат времени начала \"{parts[timeStartIndex]}\". Используйте ЧЧ:ММ:СС.";
            return false;
        }

        if (!TimeSpan.TryParse(parts[timeStartIndex + 1], out end))
        {
            error = $"неверный формат времени конца \"{parts[timeStartIndex + 1]}\". Используйте ЧЧ:ММ:СС.";
            return false;
        }

        if (end <= start)
        {
            error = $"время конца ({parts[timeStartIndex + 1]}) должно быть больше времени начала ({parts[timeStartIndex]}).";
            return false;
        }

        return true;
    }

    private Task HandlePollingErrorAsync(ITelegramBotClient botClient, Exception exception, CancellationToken cancellationToken)
    {
        _logger.LogError(exception, "Ошибка Telegram API");
        return Task.CompletedTask;
    }
}