import ffmpeg from 'fluent-ffmpeg';
import type { IAudioEditor } from '../interfaces/IAudioEditor';

export class FfmpegAudioEditor implements IAudioEditor {
  async trimAudioAsync(
    inputPath: string,
    outputPath: string,
    startSeconds: number,
    endSeconds: number,
  ): Promise<string> {
    const duration = endSeconds - startSeconds;

    await new Promise<void>((resolve, reject) => {
      ffmpeg(inputPath)
        .setStartTime(startSeconds)
        .setDuration(duration)
        .output(outputPath)
        .on('end', () => resolve())
        .on('error', (err: Error) => reject(err))
        .run();
    });

    return outputPath;
  }
}
