using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using PodcastClipperBot.Services;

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
        var token = _configuration["TelegramBotToken"];
        var botClient = new TelegramBotClient(token);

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

    private async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
    {
        // Нас интересуют только текстовые сообщения
        if (update.Message is not { } message || message.Text is not { } messageText)
            return;

        var chatId = message.Chat.Id;

        // Ожидаем команду формата: /clip https://rss.com/feed.xml 5 00:10:00 00:15:00
        if (messageText.StartsWith("/clip"))
        {
            await botClient.SendMessage(chatId, "Принято в работу. Скачиваю и обрабатываю...", cancellationToken: cancellationToken);

            try
            {
                // Парсим аргументы (для продакшена тут нужна нормальная валидация)
                var parts = messageText.Split(' ');
                var rssUrl = parts[1];
                var episodeNumber = int.Parse(parts[2]);
                var start = TimeSpan.Parse(parts[3]);
                var end = TimeSpan.Parse(parts[4]);

                // ВАЖНО: Создаем Scope (область видимости) для обработки одного сообщения
                using var scope = _serviceProvider.CreateScope();
                var clippingService = scope.ServiceProvider.GetRequiredService<PodcastClippingService>();

                // Вызываем наше ядро
                var resultFilePath = await clippingService.ProcessClipAsync(rssUrl, episodeNumber, start, end);

                // Отправляем готовый файл пользователю
                await using var fileStream = new FileStream(resultFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var inputFile = InputFile.FromStream(fileStream, $"Episode_{episodeNumber}_clip.mp3");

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