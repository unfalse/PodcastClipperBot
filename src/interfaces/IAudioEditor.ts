export interface IAudioEditor {
  // Обрезает аудио и возвращает путь к итоговому файлу
  trimAudioAsync(
    inputPath: string,
    outputPath: string,
    startSeconds: number,
    endSeconds: number,
  ): Promise<string>;
}
