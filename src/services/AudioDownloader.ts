import axios from 'axios';
import fs from 'fs';
import type { IAudioDownloader } from '../interfaces/IAudioDownloader';

export class AudioDownloader implements IAudioDownloader {
  async downloadAudioAsync(audioUrl: string, destinationPath: string): Promise<string> {
    // responseType: 'stream' — не грузим весь файл в память, читаем потоково
    const response = await axios.get<NodeJS.ReadableStream>(audioUrl, {
      responseType: 'stream',
    });

    const writer = fs.createWriteStream(destinationPath);
    response.data.pipe(writer);

    await new Promise<void>((resolve, reject) => {
      writer.on('finish', resolve);
      writer.on('error', reject);
    });

    return destinationPath;
  }
}
