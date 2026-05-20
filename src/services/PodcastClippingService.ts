import os from 'os';
import path from 'path';
import fs from 'fs';
import { randomUUID } from 'crypto';
import type { IPodcastParser } from '../interfaces/IPodcastParser';
import type { IAudioDownloader } from '../interfaces/IAudioDownloader';
import type { IAudioEditor } from '../interfaces/IAudioEditor';

export class PodcastClippingService {
  constructor(
    private readonly parser: IPodcastParser,
    private readonly downloader: IAudioDownloader,
    private readonly editor: IAudioEditor,
  ) {}

  async processClipAsync(
    rssUrl: string,
    episodeNumber: number,
    startSeconds: number,
    endSeconds: number,
  ): Promise<string> {
    const tempInputPath = path.join(os.tmpdir(), `${randomUUID()}.mp3`);
    const tempOutputPath = path.join(os.tmpdir(), `${randomUUID()}.mp3`);

    try {
      // 1. Получаем прямую ссылку на аудио из RSS
      const audioUrl = await this.parser.getEpisodeUrlAsync(rssUrl, episodeNumber);

      // 2. Скачиваем полный выпуск потоково на диск
      await this.downloader.downloadAudioAsync(audioUrl, tempInputPath);

      // 3. Вырезаем нужный отрезок через ffmpeg
      const finalFilePath = await this.editor.trimAudioAsync(
        tempInputPath,
        tempOutputPath,
        startSeconds,
        endSeconds,
      );

      return finalFilePath;
    } finally {
      // Блок finally выполнится всегда — чистим временный входной файл
      if (fs.existsSync(tempInputPath)) {
        fs.unlinkSync(tempInputPath);
      }
    }
  }
}
