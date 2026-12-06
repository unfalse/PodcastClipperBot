using PodcastClipperBot;
using PodcastClipperBot.Interfaces;
using PodcastClipperBot.Services;

var builder = Host.CreateApplicationBuilder(args);

// 1. Регистрируем IHttpClientFactory (важно сделать это до наших сервисов)
builder.Services.AddHttpClient();

// 2. Регистрируем наш парсер
// Используем AddTransient, так как сервис не хранит внутри себя никакого состояния (state)
// и его дешево создавать заново для каждой операции.
// Парсеры подкастов: каждый регистрируем как конкретный тип,
// а IPodcastParser отдаем "роутеру", который выбирает парсер по форме ссылки
// (RSS-лента или страница эпизода Podcast Addict).
builder.Services.AddTransient<RssPodcastParser>();
builder.Services.AddTransient<PodcastAddictParser>();
builder.Services.AddTransient<IPodcastParser, PodcastParserResolver>();
builder.Services.AddTransient<IAudioDownloader, AudioDownloader>();
builder.Services.AddTransient<IAudioEditor, FfmpegAudioEditor>();
builder.Services.AddTransient<PodcastClippingService>();

// Регистрация самого Worker-а (уже должна быть в шаблоне)
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();