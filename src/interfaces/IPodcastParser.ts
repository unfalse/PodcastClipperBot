export interface IPodcastParser {
  getEpisodeUrlAsync(rssUrl: string, episodeNumber: number): Promise<string>;
}
