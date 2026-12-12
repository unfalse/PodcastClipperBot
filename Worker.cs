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
        "/clip можно не писать — достаточно начать сообщение со ссылки.\n" +
        "Подходит и текст «Поделиться» из Podcast Addict: допишите время после ссылки.\n\n" +
        "Примеры:\n" +
        "/clip https://example.com/feed.xml 5 00:10:00 00:15:00\n" +
        "/clip https://podcastaddict.com/tosibosi-podcast/episode/229191037 00:10:00 00:15:00\n" +
        "https://podcastaddict.com/episode/255818137 00:00:00 00:40:00";

    private async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
    {
        // Нас интересуют только текстовые сообщения
        if (update.Message is not { } message || message.Text is not { } messageText)
            return;

        var chatId = message.Chat.Id;

        // Распознаём команду: /clip <аргументы>, аргументы без /clip, начинающиеся со ссылки,
        // а также многострочные сообщения — например, «Поделиться» из приложения Podcast Addict,
        // где название эпизода идёт первой строкой, а ссылка — на отдельной строке.
        var arguments = ClipCommandParser.FindArguments(messageText);
        if (arguments is not null)
        {
            if (!ClipCommandParser.TryParse(arguments, out var command, out var parseError))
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
                var resultFilePath = await clippingService.ProcessClipAsync(command.SourceUrl, command.EpisodeNumber, command.Start, command.End);

                // Отправляем готовый файл пользователю.
                // Имя: с номером выпуска для RSS; просто "clip.mp3" — когда номер не указан.
                await using var fileStream = new FileStream(resultFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var fileName = command.EpisodeNumber is null ? "clip.mp3" : $"Episode_{command.EpisodeNumber}_clip.mp3";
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

    private Task HandlePollingErrorAsync(ITelegramBotClient botClient, Exception exception, CancellationToken cancellationToken)
    {
        _logger.LogError(exception, "Ошибка Telegram API");
        return Task.CompletedTask;
    }
}