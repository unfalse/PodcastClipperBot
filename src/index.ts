import 'dotenv/config';
import { createBot } from './bot';

const token = process.env.TELEGRAM_BOT_TOKEN;

if (!token) {
  throw new Error('TELEGRAM_BOT_TOKEN не задан в переменных окружения.');
}

const bot = createBot(token);

bot.start({
  onStart: (botInfo) => {
    console.log(`Бот @${botInfo.username} успешно запущен.`);
  },
});
