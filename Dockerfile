# Этап 1: Сборка — компилируем TypeScript в JavaScript
FROM node:20-alpine AS build
WORKDIR /app

# Копируем манифесты и устанавливаем все зависимости (включая dev)
COPY package*.json ./
RUN npm ci

# Копируем исходники и собираем проект
COPY tsconfig.json ./
COPY src ./src
RUN npm run build

# Этап 2: Финальный образ — только то, что нужно для работы
FROM node:20-alpine AS final
WORKDIR /app

# Устанавливаем ffmpeg и чистим кэш apk
RUN apk add --no-cache ffmpeg

# Устанавливаем только продакшн-зависимости
COPY package*.json ./
RUN npm ci --omit=dev

# Копируем скомпилированный JS из этапа сборки
COPY --from=build /app/dist ./dist

ENTRYPOINT ["node", "dist/index.js"]
