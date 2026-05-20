import axios from 'axios';
import { XMLParser } from 'fast-xml-parser';
import type { IPodcastParser } from '../interfaces/IPodcastParser';

interface RssEnclosure {
  '@_url'?: string;
}

interface RssItem {
  title?: string | number;
  'itunes:episode'?: string | number;
  enclosure?: RssEnclosure;
}

export class RssPodcastParser implements IPodcastParser {
  private readonly parser = new XMLParser({
    ignoreAttributes: false,
    attributeNamePrefix: '@_',
    // Всегда возвращать массив для <item>, даже если элемент один
    isArray: (tagName) => tagName === 'item',
  });

  async getEpisodeUrlAsync(rssUrl: string, episodeNumber: number): Promise<string> {
    const response = await axios.get<string>(rssUrl, { responseType: 'text' });

    const parsed = this.parser.parse(response.data) as {
      rss?: { channel?: { item?: RssItem[] } };
    };

    const items: RssItem[] = parsed?.rss?.channel?.item ?? [];

    // 1. Ищем по тегу <itunes:episode>
    let episodeItem = items.find(
      (item) => String(item['itunes:episode'] ?? '').trim() === String(episodeNumber),
    );

    // 2. Фолбэк: ищем номер в <title>
    if (!episodeItem) {
      episodeItem = items.find((item) =>
        String(item.title ?? '').includes(String(episodeNumber)),
      );
    }

    if (!episodeItem) {
      throw new Error(`Эпизод под номером ${episodeNumber} не найден в RSS-ленте.`);
    }

    const audioUrl = episodeItem.enclosure?.['@_url'];
    if (!audioUrl) {
      throw new Error('Тег <enclosure> с аудиофайлом не найден в эпизоде.');
    }

    return audioUrl;
  }
}
