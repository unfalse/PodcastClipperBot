import { Bot, Context, InputFile } from 'grammy';
import fs from 'fs';
import { PodcastClippingService } from './services/PodcastClippingService';
import { RssPodcastParser } from './services/RssPodcastParser';
import { AudioDownloader } from './services/AudioDownloader';
import { FfmpegAudioEditor } from './services/FfmpegAudioEditor';

// ─── Константы ────────────────────────────────────────────────────────────────

const USAGE_EXAMPLE =
  'Формат команды:\n' +
  '/clip <ссылка на RSS> <номер эпизода> <начало> <конец>\n\n' +
  'Пример:\n' +
  '/clip https://example.com/feed.xml 5 00:10:00 00:15:00';

const TIME_REGEX = /^\d{2}:\d{2}:\d{2}$/;

// ─── Типы ─────────────────────────────────────────────────────────────────────

interface ParsedClipArgs {
  rssUrl: string;
  episodeNumber: number;
  startSeconds: number;
  endSeconds: number;
}

type ParseResult =
  | { ok: true; data: ParsedClipArgs }
  | { ok: false; error: string };

// ─── Вспомогательные функции ──────────────────────────────────────────────────

function timeToSeconds(time: string): number {
  const [h, m, s] = time.split(':').map(Number);
  return h * 3600 + m * 60 + s;
}

/**
 * Принимает оба формата:
 *   /clip https://... 5 00:10:00 00:15:00
 *   https://... 5 00:10:00 00:15:00
 */
function parseClipCommand(text: string): ParseResult {
  // Нормализуем: убираем /clip в начале, если есть
  const normalized = text.startsWith('/clip') ? text.slice('/clip'.length) : text;
  const parts = normalized.trim().split(/\s+/);

  if (parts.length !== 4) {
    return {
      ok: false,
      error: `ожидается 4 аргумента, получено ${parts.length}.`,
    };
  }

  const [rssUrl, episodeStr, startStr, endStr] = parts;

  const episodeNumber = Number(episodeStr);
  if (!Number.isInteger(episodeNumber) || episodeNumber < 1) {
    return {
      ok: false,
      error: `номер эпизода должен быть целым положительным числом, получено "${episodeStr}".`,
    };
  }

  if (!TIME_REGEX.test(startStr)) {
    return {
      ok: false,
      error: `неверный формат времени начала "${startStr}". Используйте ЧЧ:ММ:СС.`,
    };
  }

  if (!TIME_REGEX.test(endStr)) {
    return {
      ok: false,
      error: `неверный формат времени конца "${endStr}". Используйте ЧЧ:ММ:СС.`,
    };
  }

  const startSeconds = timeToSeconds(startStr);
  const endSeconds = timeToSeconds(endStr);

  if (endSeconds <= startSeconds) {
    return {
      ok: false,
      error: `время конца (${endStr}) должно быть больше времени начала (${startStr}).`,
    };
  }

  return { ok: true, data: { rssUrl, episodeNumber, startSeconds, endSeconds } };
}

// ─── Фабрика бота ─────────────────────────────────────────────────────────────

export function createBot(token: string): Bot {
  const bot = new Bot(token);

  const clippingService = new PodcastClippingService(
    new RssPodcastParser(),
    new AudioDownloader(),
    new FfmpegAudioEditor(),
  );

  // Общий обработчик запроса на вырезку
  async function handleClipRequest(ctx: Context, text: string): Promise<void> {
    const result = parseClipCommand(text);

    if (!result.ok) {
      await ctx.reply(`Неверный формат запроса: ${result.error}\n\n${USAGE_EXAMPLE}`);
      return;
    }

    const { rssUrl, episodeNumber, startSeconds, endSeconds } = result.data;

    await ctx.reply('Принято в работу. Скачиваю и обрабатываю...');

    let resultFilePath: string | null = null;
    try {
      resultFilePath = await clippingService.processClipAsync(
        rssUrl,
        episodeNumber,
        startSeconds,
        endSeconds,
      );

      await ctx.replyWithAudio(
        new InputFile(resultFilePath, `Episode_${episodeNumber}_clip.mp3`),
        { caption: 'Готово! Ваш отрывок.' },
      );
    } catch (err) {
      const message = err instanceof Error ? err.message : String(err);
      await ctx.reply(`Произошла ошибка: ${message}`);
    } finally {
      // Чистим итоговый файл с диска после отправки
      if (resultFilePath && fs.existsSync(resultFilePath)) {
        fs.unlinkSync(resultFilePath);
      }
    }
  }

  // Обработчик команды /clip
  bot.command('clip', async (ctx) => {
    await handleClipRequest(ctx, ctx.message?.text ?? '');
  });

  // Обработчик сообщений без команды: https://... 5 00:10:00 00:15:00
  bot.on('message:text', async (ctx) => {
    const text = ctx.message.text;
    if (text.startsWith('http://') || text.startsWith('https://')) {
      await handleClipRequest(ctx, text);
    }
  });

  return bot;
}
