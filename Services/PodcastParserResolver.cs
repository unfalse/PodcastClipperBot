using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services;

/// <summary>
/// Роутер парсеров: выбирает реализацию IPodcastParser по форме ссылки.
/// Страницы эпизодов Podcast Addict (podcastaddict.com/{подкаст}/episode/{id}
/// или короткие podcastaddict.com/episode/{id}) уходят в PodcastAddictParser,
/// всё остальное считается RSS-лентой и обрабатывается RssPodcastParser (как раньше).
/// </summary>
public class PodcastParserResolver : IPodcastParser
{
    private readonly RssPodcastParser _rssParser;
    private readonly PodcastAddictParser _podcastAddictParser;

    public PodcastParserResolver(RssPodcastParser rssParser, PodcastAddictParser podcastAddictParser)
    {
        _rssParser = rssParser;
        _podcastAddictParser = podcastAddictParser;
    }

    public async Task<string> GetEpisodeUrlAsync(string rssUrl, int? episodeNumber)
    {
        // Диспетчеризация по URL: страницы Podcast Addict узнаем по маске,
        // любую другую ссылку трактуем как RSS-ленту (поведение по умолчанию).
        IPodcastParser parser = PodcastAddictParser.CanHandleUrl(rssUrl)
            ? _podcastAddictParser
            : _rssParser;

        return await parser.GetEpisodeUrlAsync(rssUrl, episodeNumber);
    }
}
