export interface IAudioDownloader {
  // Скачивает файл и возвращает путь к сохранённому файлу на диске
  downloadAudioAsync(audioUrl: string, destinationPath: string): Promise<string>;
}
