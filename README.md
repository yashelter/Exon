# Exon — Энергоэффективный музыкальный и фоновый YouTube-клиент (.NET 10)

Мобильный Android-плеер с минимальным расходом батареи, поддержкой стриминга и офлайн-загрузки в исходном качестве (**FLAC / Hi-Res Direct Play**) с **Navidrome**, раздельным разделом **Локальных папок**, автономным фоновым модулем **YouTube** (без `WebView` в фоне и без перекодирования `FFmpeg` на телефоне), амплитудной вейвформой трека и адаптивным **SIMD-алгоритмом умного воспроизведения**.

## Структура решения (`Exon.slnx`)

* `Exon.Core` (`net10.0`) — доменная модель трёх строго изолированных разделов (`Navidrome`, `LocalStorage`, `YouTube`), компактный 432-байтный бинарный профиль трека (`byte[160]` вейвформа + `Half[128]` эмбеддинг + `BPM` + `Energy` + `ReplayGain`), SIMD-алгоритм `SmartQueueSelector`, клиенты OpenSubsonic и Companion API, локальное SQLite-хранилище.
* `Exon.Companion` (`net10.0`) — легковесный серверный микросервис (~35–45 МБ RAM, ASP.NET Core Minimal API + SQLite) рядом с Navidrome за обратным прокси **Caddy**. Проверяет стандартные креды Navidrome и отдаёт клиенту сжатые бинарные дельта-обновления профилей.
* `Exon.Indexer` (`net10.0`) — локальный GPU-индексер для Windows ПК (`DirectML` GPU / ONNX + `FFmpeg` pipe): на видеокарте считает 128D аудио-эмбеддинги, 160-полосную вейвформу, BPM и ReplayGain (не модифицируя исходные музыкальные файлы!) и батчами заливает профили в `Exon.Companion`.
* `Exon.Android` (`net10.0-android`) — нативный Android-клиент на базе AndroidX Material 3 (AMOLED-тёмная палитра) и `Media3 ExoPlayer` (`Audio Offload`, `Gapless`, `ReplayGain`, `MergingMediaSource`, `Picture-in-Picture`, кнопка «Лайк» на экране блокировки).
* `Exon.Core.Tests` (`net10.0`) — модульные и интеграционные тесты ядра, индексера и `Exon.Companion`.

---

## Быстрый старт

### 1. Развёртывание на сервере в общей сети `caddy_net`

1. Скопируй шаблон переменных и заполни путь к музыке и ключ индексера:
   ```bash
   cp .env.example .env
   nano .env
   ```
2. Подними стек (Navidrome + `exon-companion` с автоматической инициализацией прав томов под `app:1654`):
   ```bash
   docker compose up -d --build
   ```
   *(Если Navidrome у тебя уже запущен отдельным контейнером в `caddy_net`, достаточно поднять только компаньон: `docker compose up -d --build exon-companion`, указав имя существующего контейнера в `NAVIDROME_INTERNAL_URL`).*
3. Подключи `deploy/exon.caddy` в свой Caddy (в DNS добавь одну `A`/`AAAA`-запись под музыкальный поддомен, например `music.yourdomain.com` — второй поддомен для `exon-companion` не нужен, он работает по пути `/exon/*` того же домена).

### 2. Индексация треков на домашнем ПК (GPU 12 GB VRAM)

Убедись, что `ffmpeg` доступен в `PATH`, и запусти:
```powershell
dotnet run -c Release --project Exon.Indexer -- `
  --music-dir "D:\Music" `
  --server-url "https://music.yourdomain.com" `
  --user "твой_логин" `
  --password "твой_пароль" `
  --admin-key "твой-секретный-ключ-индексера"
```
*(Опционально укажи `--onnx-model "D:\Models\audio_embedder.onnx"` для внешней ONNX-модели; без флага используется встроенный 128-мерный многополосный спектрально-модуляционный эмбеддер).*

### 3. Сборка Android APK

```powershell
dotnet publish Exon.Android/Exon.Android.csproj -c Release
```
Готовый подписанный `.apk` появится в `Exon.Android/bin/Release/net10.0-android/publish/`.
