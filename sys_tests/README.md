# Системные тесты компилятора Shard (`sys_tests/`)

Набор чёрно-ящиковых тестов на реальных мини-проектах Shard. Раннер [`Shard.SysTests`](../Shard.SysTests/Shard.SysTests.csproj) **не зависит** от `Shard.Compiler` или `Shard.Cli` — он запускает произвольный внешний компилятор, реализующий [стандартный контракт `shard build` / `shard run`](../docs/testing/compiler-cli-contract.md).

## Структура директорий

```text
sys_tests/<version>/<group>/<subgroup>/<test>/{project files}
```

Примеры:
- `sys_tests/v0.2/basic/compiler_pass_program_pass/hello_world/main.shard`
- `sys_tests/v0.2/basic/compiler_pass_program_panics/proj-1/main.shard`
- `sys_tests/v0.2/basic/compiler_fails/multi_file_error/sub/broken.shard`

Уровень `<version>` (например, `v0.2`) служит исключительно для удобного разделения тестов между версиями языка — отдельного флага выбора версии нет; при необходимости можно использовать общий фильтр `--filter`.

## Запуск

```powershell
# Прогон через эталонный Shard.Cli (.NET)
dotnet build Shard.sln
dotnet run --project Shard.SysTests -- --compiler dotnet --compiler-arg Shard.Cli/bin/Debug/net10.0/Shard.Cli.dll --tests sys_tests --verbose

# Прогон на любом стороннем компиляторе, реализующем `shard build` / `shard run`
dotnet run --project Shard.SysTests -- --compiler path/to/shard --tests sys_tests

# Фильтр по подстроке пути (версия, группа, подгруппа или имя теста)
dotnet run --project Shard.SysTests -- --compiler dotnet --compiler-arg Shard.Cli/bin/Debug/net10.0/Shard.Cli.dll --filter compiler_pass_program_panics
```

Переменные окружения:
- `SHARD_COMPILER` — исполняемый файл компилятора (по умолчанию `shard`).
- `SHARD_COMPILER_ARGS` — дополнительные ведущие аргументы (через пробел).

Параметры `Shard.SysTests`:
- `--compiler <cmd>` — исполняемый файл компилятора.
- `--compiler-arg <arg>` — ведущий аргумент (можно указывать несколько раз).
- `--tests <dir>` — корневая директория тестов (по умолчанию `./sys_tests`).
- `--filter <substring>` — запускать только тесты, чей ID (`<version>/<group>/<subgroup>/<test>`) содержит `<substring>`.
- `--timeout <seconds>` — таймаут на шаг `build` / `run` (по умолчанию `60`).
- `--run-mode artifact|direct` — `artifact` (по умолчанию: `build -o` -> `run --artifact`) или `direct` (`build -o` -> `run <project-dir>`).
- `-j, --jobs <count>` — максимальное число параллельно выполняемых тестов (по умолчанию `min(число ядер CPU, 8)`; `1` — последовательный запуск).
- `--keep-artifacts` — не удалять временные директории артефактов.
- `--verbose` — печатать время выполнения и для успешных тестов.

## Файлы описания теста (внутри `<test>/`)

Все `*.shard` (кроме `*.tests.shard`) компилируются компилятором как проект. Остальные файлы игнорируются компилятором и используются тестером:

| Файл | Назначение |
|---|---|
| `test.json` | Необязательный манифест теста (`expect`, `exitCode`, `stdin`, `stdout`, `stdoutMode`, `stderr`, `stderrMode`, `panic`, `errors`, `warnings`, `allowExtraErrors`, `allowExtraWarnings`, `timeoutSeconds`, `description`) |
| `stdin.txt` | Стандартный ввод программы (UTF-8; переводы строк нормализуются к `\n`) |
| `stdout.txt` | Ожидаемый стандартный вывод программы |
| `stderr.txt` | Ожидаемый `stderr` (для `run` / `compile_pass`) |
| `errors.txt` | Эталонные строки стандартизированных ошибок (`error[CODE]: loc: msg`) |
| `panic.txt` | Эталонный `stderr` при панике (`panic: <message>`) |

Если `test.json` отсутствует, режим выводится автоматически:
- есть `errors.txt` → `compile_fail`;
- есть `panic.txt` → `panic`;
- иначе → `run` (код выхода `0`).

### Значения `expect` в `test.json`

- `run` — `shard build` успешен (`0`), затем `shard run` завершается с `exitCode` (по умолчанию `0`), проверяются `stdout` и `stderr` (по умолчанию `stderr` должен быть пуст).
- `compile_pass` — `shard build` успешен (`0`), программа не запускается (подходит для библиотечных проектов без `main()`). Можно дополнительно проверять `warnings`.
- `compile_fail` — `shard build` завершается с ненулевым кодом, проверяются стандартизированные ошибки (`errors` или `errors.txt`).
- `panic` — `shard build` успешен (`0`), затем `shard run` завершается с `exitCode` (по умолчанию `101`) и выводит стандартизированную панику `panic: <message>` в `stderr`. При наличии `stdout.txt`/`stdout` проверяется и вывод до паники.

### Режимы сравнения `stdoutMode` / `stderrMode`

- `exact` (по умолчанию, если ожидание задано) — точное совпадение после нормализации `\r\n` → `\n`.
- `contains` — ожидаемая подстрока присутствует в выводе.
- `regex` — вывод соответствует регулярному выражению .NET.
- `ignore` — поток не проверяется.

## Поля матчеров в `errors` / `warnings`

```json
{
  "severity": "error",
  "code": "E_COMPILE",
  "file": "sub/broken.shard",
  "line": 2,
  "column": 5,
  "message": "...",
  "messageContains": "...",
  "messageRegex": "..."
}
```

## Поля матчера `panic`

Можно указать строку (точное совпадение сообщения после `panic: `) или объект:

```json
{
  "message": "unexpected null",
  "messageContains": "unexpected",
  "messageRegex": "^unexpected"
}
```
