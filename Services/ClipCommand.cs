namespace PodcastClipperBot.Services;

/// <summary>
/// Разобранная команда на обрезку: откуда брать аудио и какой отрезок вырезать.
/// </summary>
public sealed record ClipCommand(string SourceUrl, int? EpisodeNumber, TimeSpan Start, TimeSpan End);
