# TODO: Обработка ошибок в языке Shard (`T or E`, `error`, `or`)

## 1. Трёхуровневая модель ошибок

В Shard чётко разделяются три вида сбоев:

1. **Отсутствие значения / тривиальная неудача -> `T?` (nullable)**
   - Когда причина не важна: `s.indexOf("a") -> int?`, `list.firstOrNull() -> T?`.
   - Работает через `?:`, `is [not] null`.

2. **Ожидаемая ошибка с причиной -> `T or E` (`error`-типы)**
   - Когда вызывающий код должен знать, *что именно* пошло не так (IO, парсинг, валидация, сеть).
   - Ошибка **возвращается** как значение, а не выбрасывается.

3. **Баги и фатальные системные сбои -> Паника (C# `Exception`)**
   - `OutOfMemoryException`, `StackOverflowException`, выход за границы массива, нарушение инвариантов.
   - Не заворачиваются в `T?` или `T or E`. Выбрасываются на уровне рантайма .NET и завершают выполнение (или ловятся только на верхней границе хоста).

---

## 2. Объявление семейств ошибок (`error`)

Ключевое слово `error` задаёт одиночную ошибку или закрытое семейство вариантов ошибки:

```shard
// Одиночная ошибка без полей и тела (фигурные скобки опускаются)
error NotFound

// Семейство вариантов
error IoError {
    NotFound(string path)
    AccessDenied(string path)
    UnexpectedEnd
}
```

### Семантика:
- Варианты без полей пишутся без скобок (`UnexpectedEnd`).
- Одиночный `error` без вариантов пишется без `{}` (`error NotFound`).
- **Оборачивание ошибок:** вместо преобразования ошибок в строки принято заворачивать внутреннюю ошибку целиком (с сохранением типа и данных):
  ```shard
  error ReadPortError {
      IoError(IoError inner)
      ParseError(ParseError inner)
  }
  ```
- **Пространства имён:** `ErrorType` и `ErrorName` находятся в разных пространствах имён, поэтому имя варианта внутри `error` может совпадать с именем оборачиваемого типа (`IoError(IoError inner)`).
- **Проверка типа и smart-cast:** оператор `is` проверяет конкретный вариант и сужает тип переменной внутри ветки (smart-cast), открывая прямой доступ к полям:
  ```shard
  if (err is IoError.NotFound) {
      ConsoleOutput.writeLine("Missing file: {err.path}")
  }
  ```

---

## 3. Сигнатуры функций (`T or E`)

Функция, способная вернуть типизированную ошибку, использует оператор `or` в возвращаемом типе:

```shard
fun readFile(string filePath) with FileSystemRead -> File or IoError
fun writeFile(string filePath, string text) with FileSystemWrite -> void or IoError
fun findUser(int id) with Db -> User? or DbError
```

### Ограничения для v1:
- `or` в типе бинарен: `ValueType or ErrorType`.
- Правая часть `ErrorType` должна быть `error`-типом.
- `or` используется только в типах и выражениях обработки ошибок (логическое ИЛИ для `bool` — по-прежнему `||`).

---

## 4. Обработка в точке вызова (выражение `or`)

При вызове функции, возвращающей `T or E`, результат `T` нельзя использовать напрямую без обработки ошибки через `or`. В правой части `or` неявно доступна переменная **`error`** (аналог `it` в Kotlin), имеющая тип `E`.

### Основные сценарии использования `or`:

1. **Оборачивание и ранний возврат варианта ошибки текущей функции**
   Имя конструктора варианта ищется в возвращаемом `ErrorType` текущей функции:
   ```shard
   fun readPort(string path) with FileSystemRead -> int or ReadPortError {
       val text = readFile(path).readText() or IoError(error)
       val port = String::parseInt(text) or ParseError(error)
       return port
   }
   ```
   *(Компилятор проверяет, что `IoError` — валидный вариант `ReadPortError`, и генерирует ранний `return` этой ошибки).*

2. **Прямой проброс ошибки без оборачивания** (когда типы ошибок совпадают)
   ```shard
   fun readConfigText(string path) with FileSystemRead -> string or IoError {
       val file = readFile(path) or error
       return file.readText() or error
   }
   ```

3. **Fallback-значение (примитив, выражение или блок)**
   Если правая часть имеет тип `T` (тип успешного результата):
   ```shard
   val text = readText(path) or ""
   val text2 = readText(path) or {
       ConsoleOutput.writeLine("Read failed, using empty")
       ""
   }
   ```

4. **Превращение ошибки в `null` (`T or E` -> `T?`)**
   Связывает `T or E` с nullable и `?:` без дублирования методов в `stl`:
   ```shard
   val maybePort = String::parseInt(raw) or null   // тип: int?
   val port = maybePort ?: 8080
   ```

5. **Эскалация в панику**
   ```shard
   val text = readText(path) or panic(error)
   ```

### Разрешение неоднозначности:
- Если справа от `or` стоит вызов конструктора варианта целевого `ErrorType` текущей функции или `error` (совпадающий с `ErrorType` функции) — выполняется ранний `return`.
- Если справа от `or` стоит выражение типа `T` — оно используется как fallback-значение.
- Для явного управления потоком допускается `or return ...`.

---

## 5. План реализации в C#-бэкенде (Codegen)

1. **`T or E` -> `ShardResult<T, E>`**
   - Генерируется как `readonly struct ShardResult<T, E>` (без аллокаций в куче):
      - `bool IsOk`
      - `T Value`
      - `E Error`
   - Для `void or E` используется `ShardResult<ShardUnit, E>` (или специализированный `ShardError<E>`).

2. **`error` -> Иерархия C# `record`**
   - Одиночный `error NotFound` -> `public sealed record NotFound;`
   - Семейство `error IoError { NotFound(string path), UnexpectedEnd }` ->
     ```csharp
     public abstract record IoError {
         public sealed record NotFound(string Path) : IoError;
         public sealed record UnexpectedEnd : IoError;
     }
     ```
   - Нативные `is`-проверки и pattern matching C# для smart-cast работают из коробки.

3. **Выражение `val x = expr or ...` -> плоский `if`**
   - Никаких `try/catch` внутри пользовательского кода:
     ```csharp
     var __res0 = String.ParseInt(text);
     if (!__res0.IsOk) {
         var error = __res0.Error;
         return ShardResult<int, ReadPortError>.Err(new ReadPortError.ParseError(error));
     }
     var port = __res0.Value;
     ```

4. **Граница стандартной библиотеки (`stl`)**
   - В системных обёртках C# (например, `FileSystem`) ловятся **только** ожидаемые BCL-исключения (`FileNotFoundException`, `UnauthorizedAccessException`, `IOException`, `ArgumentException` для пути) и переводятся в `IoError.*`.
   - Системные исключения (`OutOfMemoryException` и т.п.) **не ловятся** и продолжают падать как паника.