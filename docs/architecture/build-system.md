# Система сборки (`Shard.Build`), `SHARD_HOME` и Docker

> [CODE_DOCS](../../CODE_DOCS.md) · [Документация](../README.md) · [Модульная компиляция](modular-compilation.md) · [CLI и STD](cli-and-std.md)

## 1. Обзор

Проектная сборка реализована в `Shard.Build/` (тонкий фасад CLI — `Shard.Cli/StandardCliDispatcher.cs`):

- **Манифест `shard.toml`:** `[package]`, `[workspace]`, `[dependencies]` (`path` / `prebuilt`), `[native]`, `[profile.debug]`, `[profile.release]`.
- **Zero-config:** при отсутствии `shard.toml` команды `build`, `run`, `test`, `check` синтезируют виртуальный манифест в памяти (`src = "."`, `kind = auto`).
- **Команды CLI:**
  - `shard new <name> [--app|--lib|--workspace]`
  - `shard build [path] [-p|--package <name>] [-o|--out <dir>] [--backend c|csharp] [--release] [--target <triple>]`
  - `shard run [path] [-p|--package <name>] [--backend c|csharp] [--release] [--target <triple>] [-- <app-args...>]`
  - `shard run --artifact <output-dir> [-- <app-args...>]`
  - `shard test [path] [-p|--package <name>] [--filter <substr>] [--backend c|csharp]`
  - `shard check [path] [-p|--package <name>]`
  - `shard pack [path] [-p|--package <name>] [--release|--all-profiles] -o|--out <dir>`
  - `shard prebuild-std [--release|--all-profiles] [--target <triple>]`
  - `shard clean [path]`

---

## 2. Общий кэш `SHARD_HOME` и команда `shard prebuild-std`

Без `SHARD_HOME` предсобранные архивы `libshard_rt.a` (`rt-<hash>.a`), заголовки `include/shard_rt.h` и `std` (`std-*.a` + `std-*.smeta`) хранятся локально внутри каждого проекта или воркспейса:

```text
<project-or-workspace>/.shard/cache/<target>-<profile>/
```

Если задать переменную окружения **`SHARD_HOME`** (например, `/opt/shard` в Docker или `C:\shard-home` локально), общий кэш `rt` и `std` переносится туда:

```text
$SHARD_HOME/cache/<target>-<profile>/
├── include/
│   └── shard_rt.h
├── rt-<hash>.a
├── rt-obj-<hash>/*.{c,o}
└── std/
    ├── std-<profile>-<target>-abi1.a
    ├── std-<profile>-<target>-abi1.smeta
    └── std-<profile>-<target>-abi1.{c,o}
```

Артефакты самих проектов (`pkgs/<pkg>-<hash>/` и `out/<profile>/`) по-прежнему остаются в локальном `.shard/` проекта и не смешиваются между проектами.

### Как работает `shard prebuild-std`

```powershell
# PowerShell (Windows)
$env:SHARD_HOME = "C:\shard-home"
shard prebuild-std                  # только debug
shard prebuild-std --release        # только release
shard prebuild-std --all-profiles   # debug, release и test
```

```bash
# Bash / Docker (Linux)
export SHARD_HOME=/opt/shard
shard prebuild-std --release
# или все профили:
shard prebuild-std --all-profiles
```

- Требует установленной переменной `SHARD_HOME` (иначе завершается с ошибкой `E_USAGE`).
- Компилирует `rt-<hash>.a` и `std-*.a` + `std-*.smeta` в `$SHARD_HOME/cache/<target>-<profile>/` с использованием активного C11-тулчейна (`SHARD_CC` / `SHARD_AR`).
- В дальнейшем любой `shard build`, `shard run` или `shard test` при том же `SHARD_HOME` **переиспользует** готовые `rt` и `std` без повторной компиляции и без дублирования в `.shard/` проекта.
- При изменении исходников `Shard.Cli/std/**`, флагов профиля, `SHARD_CC`, `target_triple` или `shard_abi_version` кэш автоматически инвалидируется по хешу (`source_hash` / `rt_hash`).

> [!NOTE]
> В режиме `SHARD_HOME` исходники `Shard.Cli/std/**/*.shard` по-прежнему должны лежать рядом с `shard.dll` — компилятор вычисляет по ним `source_hash` (это занимает миллисекунды, но гарантирует защиту от рассинхрона `std`). Сама `std` при попадании в кэш не парсится и не компилируется.

---

## 3. Пример использования в Docker (multi-stage)

```dockerfile
# --- Stage 1: builder-образ с компилятором и прогретым SHARD_HOME ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS shard-builder

RUN apt-get update && apt-get install -y --no-install-recommends \
    gcc libc6-dev binutils \
    && rm -rf /var/lib/apt/lists/*

ENV SHARD_HOME=/opt/shard

WORKDIR /shard
COPY . .
RUN dotnet build Shard.Cli -c Release --no-restore || dotnet build Shard.Cli -c Release

# Один раз компилируем libshard_rt.a и std в /opt/shard/cache/<target>-release/
RUN dotnet /shard/Shard.Cli/bin/Release/net10.0/shard.dll prebuild-std --release

# --- Stage 2: сборка конкретного сервиса (std и rt НЕ пересобираются) ---
FROM shard-builder AS app-build
WORKDIR /app
COPY examples/shard-bucks/shard.toml ./
COPY examples/shard-bucks/*.shard ./
RUN dotnet /shard/Shard.Cli/bin/Release/net10.0/shard.dll build --release

# --- Stage 3: минимальный runtime-образ ---
FROM debian:bookworm-slim AS runtime
COPY --from=app-build /app/.shard/out/release/shard_bucks /usr/local/bin/shard_bucks
ENTRYPOINT ["/usr/local/bin/shard_bucks"]
```

При использовании **Docker BuildKit** кэш также можно монтировать между запусками без пересборки базового слоя:

```dockerfile
RUN --mount=type=cache,target=/opt/shard/cache \
    SHARD_HOME=/opt/shard dotnet /shard/Shard.Cli/bin/Release/net10.0/shard.dll build --release
```

---

## 4. `prebuilt`-библиотеки (пользовательские пакеты)

Для собственных библиотек (`kind = "lib"`) используется отдельный контракт `shard pack`:

```bash
shard pack path/to/my-lib --release -o /opt/shard/packages/my-lib
```

```toml
[dependencies]
my_lib = { prebuilt = "/opt/shard/packages/my-lib" }
```

В отличие от `std`, такие пакеты не требуют исходников `.shard` на стороне потребителя и проверяются по `shard_abi_version`, `target_triple` и `build_mode` (`error[E_PREBUILT_INCOMPATIBLE]` при несовпадении).
