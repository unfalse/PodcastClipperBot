using System.Net.Http;
using System.Xml.Linq;
using PodcastClipperBot.Interfaces;

namespace PodcastClipperBot.Services
{
    public class RssPodcastParser : IPodcastParser
    {
        private readonly IHttpClientFactory _httpClientFactory;
        // Внедряем фабрику через конструктор
        public RssPodcastParser(IHttpClientFactory httpClientFactory)
        {
            _httpClientFactory = httpClientFactory;
        }
        async Task<string> IPodcastParser.GetEpisodeUrlAsync(string rssUrl, int? episodeNumber)
        {
            // Для RSS-ленты номер эпизода обязателен: только он определяет, какой выпуск брать.
            // Если номер не указан, значит команда была в формате «ссылка уже на конкретный выпуск» —
            // лента так не умеет, честно объясняем это пользователю.
            if (episodeNumber is null)
                throw new InvalidOperationException(
                    "Для RSS-ленты нужно указать номер эпизода. " +
                    "Формат: /clip <ссылка> <номер_эпизода> <начало> <конец>");

            // 1. Создаем клиента и скачиваем XML асинхронно
            var client = _httpClientFactory.CreateClient();

            // Используем GetStringAsync, чтобы не блокировать поток во время загрузки
            var xmlContent = await client.GetStringAsync(rssUrl);

            // 2. Парсим XML в объект XDocument
            var document = XDocument.Parse(xmlContent);

            // Пространство имен iTunes (стандарт для большинства подкастов)
            XNamespace itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";

            // 3. Ищем <item>, у которого <itunes:episode> совпадает с нашим номером
            var episodeItem = document.Descendants("item")
                .FirstOrDefault(x => x.Element(itunes + "episode")?.Value == episodeNumber.Value.ToString());

            // Если тега <itunes:episode> нет, можно сделать фолбэк на поиск номера в <title>
            if (episodeItem == null)
            {
                episodeItem = document.Descendants("item")
                    .FirstOrDefault(x => x.Element("title")?.Value.Contains(episodeNumber.Value.ToString()) == true);
            }

            if (episodeItem == null)
                throw new Exception($"Эпизод под номером {episodeNumber.Value} не найден в RSS-ленте.");

            // 4. Достаем ссылку на аудиофайл из тега <enclosure url="..." />
            var enclosure = episodeItem.Element("enclosure");
            var audioUrl = enclosure?.Attribute("url")?.Value;

            if (string.IsNullOrEmpty(audioUrl))
                throw new Exception("Тег <enclosure> с аудиофайлом не найден в эпизоде.");

            return audioUrl;
        }
    }
}
