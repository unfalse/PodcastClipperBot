# Этап 1: Сборка приложения
# Используем тяжелый SDK-образ со всеми инструментами сборки
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Копируем файл проекта и восстанавливаем зависимости (nuget)
# Это делается отдельным шагом для кэширования слоев Docker
COPY ["PodcastClipperBot.csproj", "./"]
RUN dotnet restore "./PodcastClipperBot.csproj"

# Копируем остальной код и собираем релизную версию
COPY . .
RUN dotnet publish "PodcastClipperBot.csproj" -c Release -o /app/publish /p:UseAppHost=false

# Этап 2: Создание финального образа для работы (Runtime)
# Используем легкий образ только со средой выполнения
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS final
WORKDIR /app

# САМАЯ ВАЖНАЯ СТРОЧКА ДЛЯ ТВОЕГО БОТА: 
# Обновляем пакеты Linux-контейнера и устанавливаем ffmpeg и curl.
# ffmpeg — обрезка аудио, curl — запасная стратегия загрузки страниц
# (Cloudflare на podcastaddict.com пускает разные TLS-клиенты по-разному).
RUN apt-get update \
    && apt-get install -y ffmpeg curl \
    && rm -rf /var/lib/apt/lists/* # Очищаем кэш apt, чтобы уменьшить вес образа

# Копируем собранное приложение из первого этапа
COPY --from=build /app/publish .

# Запускаем нашего Worker-а
ENTRYPOINT ["dotnet", "PodcastClipperBot.dll"]