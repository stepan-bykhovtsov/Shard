from pathlib import Path


def collect_shard_files(output_file="result.md", recursive=True):
    current_dir = Path.cwd()
    pattern = "**/*" if recursive else "*"

    files = sorted(
        [
            p
            for p in current_dir.glob(pattern)
            if p.is_file()
            and p.suffix.lower() in [".shard"]
            and "bin" not in p.relative_to(current_dir).parts
        ]
    )

    if not files:
        print("Файлы с расширениями .shard не найдены.")
        return

    # Записываем результат (без BOM)
    with open(output_file, "w", encoding="utf-8") as out:
        out.write("---\n\n")

        for file_path in files:
            display_name = (
                file_path.relative_to(current_dir)
                if recursive
                else file_path.name
            )

            try:
                # Используем 'utf-8-sig' — он автоматически отсекает BOM, если он есть
                with open(
                        file_path, "r", encoding="utf-8-sig", errors="replace"
                ) as f:
                    content = f.read()

                out.write(f"`{display_name}`\n")
                out.write("```shard\n")
                out.write(content)
                if not content.endswith("\n"):
                    out.write("\n")
                out.write("```\n\n")

            except Exception as e:
                print(f"Ошибка при чтении {file_path}: {e}")

        out.write("---\n")

    print(
        f"Готово! Обработано файлов: {len(files)}. Результат сохранен в '{output_file}'."
    )


if __name__ == "__main__":
    collect_shard_files(output_file="result.md", recursive=True)