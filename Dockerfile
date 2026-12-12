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

# Этап 1b: curl-impersonate — клиент с TLS-отпечатком настоящего Safari.
# Некоторые аудиохостинги фильтруют клиентов по TLS-отпечатку и не отвечают
# обычным .NET/curl (соединение зависает на рукопожатии). Бинарник нужен только
# как запасной способ скачивания аудио (см. AudioDownloader).
FROM lwthiker/curl-impersonate:0.6-chrome AS curlimpersonate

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

# Копируем curl-impersonate из промежуточного образа. Это musl-бинарник,
# поэтому рядом кладём musl-загрузчик и musl-libz; шелл-обёртке правим shebang на /bin/sh.
COPY --from=curlimpersonate /lib/ld-musl-x86_64.so.1 /lib/ld-musl-x86_64.so.1
COPY --from=curlimpersonate /lib/libz.so.1 /lib/libz.so.1
COPY --from=curlimpersonate /usr/local/bin/curl-impersonate-chrome /usr/local/bin/curl-impersonate-chrome
COPY --from=curlimpersonate /usr/local/bin/curl_safari15_3 /usr/local/bin/curl_safari15_3
RUN sed -i '1s|.*|#!/bin/sh|' /usr/local/bin/curl_safari15_3 \
    && chmod +x /usr/local/bin/curl_safari15_3 /usr/local/bin/curl-impersonate-chrome

# Копируем собранное приложение из первого этапа
COPY --from=build /app/publish .

# Запускаем нашего Worker-а
ENTRYPOINT ["dotnet", "PodcastClipperBot.dll"]