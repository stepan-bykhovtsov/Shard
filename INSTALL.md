# Установка Shard (Windows x64) и плагина JetBrains

Этот релиз содержит:
- **`shard_win64.zip`** — Native AOT сборку `shard.exe`, стандартную библиотеку `std/` и предсобранный кэш `cache/` (`libshard_rt` + `std` для профилей `debug`, `release`, `test`).
- **`shard_alpine_x64.tar.gz`** — Native AOT сборку `shard` для Alpine Linux (musl x64 / Docker) вместе с `std/` и предсобранным кэшем `cache/`.
- **`updatePlugins.xml`** — конфигурацию пользовательского репозитория плагинов для IDE JetBrains (IntelliJ IDEA, Rider и др.).
- **`Shard.IntelliJ-<version>.zip`** — архив плагина **Shard Language** (на него ссылается `updatePlugins.xml`).

---

## 1. Установка компилятора `shard` (Windows x64)

### Шаг 1. Распакуйте архив
Распакуйте `shard_win64.zip` в удобную папку, например:

```text
C:\tools\shard\
├── shard.exe
├── std\
├── cache\
└── INSTALL.md
```

### Шаг 2. Добавьте каталог в `PATH`
**Через PowerShell (для текущего пользователя):**
```powershell
$shardDir = "C:\tools\shard"
$userPath = [Environment]::GetEnvironmentVariable("Path", "User")
if (($userPath -split ';') -notcontains $shardDir) {
    [Environment]::SetEnvironmentVariable("Path", "$userPath;$shardDir", "User")
}
```

*(Либо через интерфейс: `Win` → «Изменение системных переменных среды» → «Переменные среды...» → `Path` → «Создать» → `C:\tools\shard`.)*

### Шаг 3. Задайте переменную окружения `SHARD_HOME`
Укажите тот же каталог, в который вы распаковали архив — именно в `$SHARD_HOME\cache\<target>-<profile>\` находится предсобранный кэш `libshard_rt` и `std`.

```powershell
[Environment]::SetEnvironmentVariable("SHARD_HOME", "C:\tools\shard", "User")
```

### Шаг 4. Перезапустите терминал и проверьте
```powershell
echo $env:SHARD_HOME
shard --help
```

### Требование: C11-тулчейн
Для сборки и запуска программ через основной C11-бэкенд установите MinGW-w64 UCRT (`gcc` + `ar`), например через MSYS2 (`C:\msys64\ucrt64\bin`), и добавьте его в `PATH` (либо задайте переменные `SHARD_CC` и `SHARD_AR`).

---

## 2. Использование в Docker (Alpine Linux x64)

```dockerfile
FROM alpine:3.21 AS shard-build
ARG SHARD_TAG=pr-1
RUN apk add --no-cache curl tar gcc musl-dev binutils \
    && mkdir -p /opt/shard \
    && curl -fsSL "https://github.com/<owner>/<repo>/releases/download/${SHARD_TAG}/shard_alpine_x64.tar.gz" \
       | tar -xz -C /opt/shard
ENV SHARD_HOME=/opt/shard
ENV PATH="/opt/shard:${PATH}"

WORKDIR /app
COPY . .
RUN shard build --release
```

---

## 3. Установка плагина для JetBrains (IntelliJ IDEA / Rider)

> JetBrains использует XML-формат **`updatePlugins.xml`** (не YAML) для пользовательских репозиториев плагинов.

1. Откройте **Settings / Preferences → Plugins**.
2. Нажмите значок шестерёнки **⚙️ → Manage Plugin Repositories...**.
3. Нажмите **+** и вставьте **прямой URL** файла `updatePlugins.xml` из релиза (например:
   `https://github.com/<owner>/<repo>/releases/download/<tag>/updatePlugins.xml`).
4. Подтвердите (**OK**), перейдите на вкладку **Marketplace**, найдите **Shard Language** и нажмите **Install**.
5. Перезапустите IDE.

*Альтернатива (офлайн):* скачайте `Shard.IntelliJ-<version>.zip` из того же релиза и установите через **⚙️ → Install Plugin from Disk...**.
