# Exon — Энергоэффективный музыкальный и фоновый YouTube-клиент (.NET 10)

Мобильный Android-плеер с минимальным расходом батареи, поддержкой стриминга и офлайн-загрузки в исходном качестве (**FLAC / Hi-Res Direct Play**) с **Navidrome**, автономным фоновым модулем **YouTube** (без `WebView` в фоне и без перекодирования на телефоне, с FFmpeg для исправления контейнеров HLS/DASH), амплитудной вейвформой трека и адаптивным **SIMD-алгоритмом умного воспроизведения**.

## Структура решения (`Exon.slnx`)

* `Exon.Core` (`net10.0`) — доменная модель двух изолированных разделов (`Navidrome`, `YouTube`), компактный 432-байтный бинарный профиль трека (`byte[160]` вейвформа + `Half[128]` эмбеддинг + `BPM` + `Energy` + `ReplayGain`), SIMD-алгоритм `SmartQueueSelector`, клиенты OpenSubsonic и Companion API, локальное SQLite-хранилище.
* `Exon.Companion` (`net10.0`) — легковесный серверный микросервис (~35–45 МБ RAM, ASP.NET Core Minimal API + SQLite) рядом с Navidrome за обратным прокси **Caddy**. Проверяет стандартные креды Navidrome и отдаёт клиенту сжатые бинарные дельта-обновления профилей.
* `Exon.Indexer` (`net10.0`) — локальный GPU-индексер для Windows ПК (`DirectML` GPU / ONNX + `FFmpeg` pipe): на видеокарте считает 128D аудио-эмбеддинги, 160-полосную вейвформу, BPM и ReplayGain (не модифицируя исходные музыкальные файлы!) и батчами заливает профили в `Exon.Companion`.
* `Exon.Android` (`net10.0-android`) — нативный Android-клиент на базе AndroidX Material 3 (AMOLED-тёмная палитра) и `Media3 ExoPlayer` (`Audio Offload`, `Gapless`, `ReplayGain`, `MergingMediaSource`, `Picture-in-Picture`, кнопка «Лайк» на экране блокировки).
* `Exon.Core.Tests` (`net10.0`) — модульные и интеграционные тесты ядра, индексера и `Exon.Companion`.

---

## Быстрый старт

### 1. Развёртывание на сервере рядом с существующим `~/MediaServer`

Твой `~/MediaServer/docker-compose.yml` трогать вообще не нужно — `exon-companion` сам подключается к существующему контейнеру `navidrome:4533` внутри `caddy_net`.

1. Склонируй репозиторий в `~/Exon`, создай `.env` и сгенерируй ключ индексера:
   ```bash
   cd ~/Exon
   cp .env.example .env
   sed -i "s/replace_with_long_random_hex_key/$(openssl rand -hex 32)/" .env
   cat .env
   ```
2. Запусти `exon-companion`:
   ```bash
   docker compose up -d --build
   ```
3. В `~/proxy/sites/media.caddy` обнови блок `music.funandchecks.ru` по шаблону из `deploy/exon.caddy` и перезагрузи Caddy.

Для подключения приложения используйте HTTPS. Исключения для HTTP в Android ограничены localhost, 127.0.0.1 и именами .local. Отдельный доступ к папкам телефона больше не требуется.

Удаление музыки через Companion по умолчанию отключено. Для включения укажите в `.env` переменную `EXON_DELETE_ALLOWED_USERS` со списком логинов администраторов Navidrome через запятую. Эти пользователи смогут удалять файлы из подключённого каталога музыки.

### 2. Индексация треков на домашнем ПК (GPU 12 GB VRAM + папка Syncthing)

Укажи локальную папку на ПК (которая синхронизируется у тебя через Syncthing) и запусти:
```powershell
dotnet run -c Release --project Exon.Indexer -- `
  --music-dir "D:\Syncthing\Music" `
  --server-url "https://music.funandchecks.ru" `
  --user "твой_логин" `
  --password "твой_пароль" `
  --admin-key "ключ_EXON_ADMIN_KEY_из_env"
```
*(Опционально укажи `--onnx-model "D:\Models\audio_embedder.onnx"` для внешней ONNX-модели; без флага используется встроенный 128-мерный многополосный спектрально-модуляционный эмбеддер).*

### 3. Сборка Android APK

```powershell
dotnet publish Exon.Android/Exon.Android.csproj -c Release
```
Готовый подписанный `.apk` появится в `Exon.Android/bin/Release/net10.0-android/publish/`.

### 4. Релизы и обновления приложения

GitHub Actions собирает Android APK после отправки тега вида `v1.2.3`, публикации релиза или ручного запуска workflow `Build and attach Android release` с существующим тегом. Сборка использует код выбранного тега, запускает тесты, проверяет подпись APK и прикрепляет файл `Exon-v1.2.3-android.apk` к GitHub Release.

Для подписи используются четыре секрета репозитория в GitHub Actions — `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASS`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASS`. Все релизы подписываются одним постоянным ключом. Локальная резервная копия хранится в исключённой из Git папке `.signing/`.

`versionCode` вычисляется из тега по формуле `major * 1000000 + minor * 1000 + patch`. Старший компонент допускает значения до 2099, остальные — до 999. Следующая версия релиза должна быть больше предыдущей.

```powershell
git tag v1.0.1
git push origin v1.0.1
```

При запуске Exon автоматически проверяет публичные GitHub Releases с интервалом шесть часов. В настройках доступна кнопка ручной проверки, загрузки и установки обновления. Установка подтверждается в Android. Приложение проверяет размер файла, пакет, версию и совпадение подписи.

При переходе с debug-APK на постоянный ключ потребуется одна переустановка. Перед удалением debug-сборки сохраните нужные данные и локальные загрузки. Последующие релизные APK устанавливаются поверх приложения.
