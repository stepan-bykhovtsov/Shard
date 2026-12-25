"""Tests for Markdown guide parsing and CPT chunking."""

from __future__ import annotations

import tempfile
import unittest
from pathlib import Path

from shard_ml.parsers.guide_parser import (
    build_cpt_chunks,
    collect_guide_files,
    detect_language,
    parse_guide_file,
)


class GuideParserTests(unittest.TestCase):
    def test_collect_excludes_readme_and_ignores_non_md(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            book = root / "docs" / "guides" / "book"
            book.mkdir(parents=True)
            (book / "README.md").write_text("# Index\n", encoding="utf-8")
            (book / "1_Intro.md").write_text("# Chapter\n", encoding="utf-8")
            (book / "collect.py").write_text("print('hi')\n", encoding="utf-8")
            (book / "collected.txt").write_text("dump\n", encoding="utf-8")

            files = collect_guide_files(root, ["docs/guides/book"], exclude_globs=["**/README.md"])
            self.assertEqual([f.name for f in files], ["1_Intro.md"])

    def test_ignores_headings_inside_fences_and_extracts_qa(self) -> None:
        md = """# Глава 1.1. Философия Shard

> [Оглавление](../README.md) · [Далее](2.md)

---

## Быстрый старт

Здесь описана основа языка Shard с понятным примером кода для компиляции в C# / .NET 10.

```powershell
# Это комментарий в PowerShell, а не заголовок Markdown!
dotnet run --project Shard.Cli -- main.shard
```

```shard
fun main() {
    val x = 1
}
```

## Практика и самопроверка

1. **Вопрос на понимание.** Почему `helper()` без `with ConsoleOutput` не скомпилируется?
2. **Практика.** Когда удобнее узкая capability `ConsoleOutput`?

<details>
<summary>Показать решение</summary>

1. Capabilities проверяются локально по сигнатуре каждой функции.
2. Когда функции нужен только вывод без ввода и часов.

</details>
"""
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            chapter = root / "docs" / "guides" / "book" / "01" / "1_Start.md"
            chapter.parent.mkdir(parents=True)
            chapter.write_text(md, encoding="utf-8")

            sections = parse_guide_file(chapter, root, "v0.2", min_section_chars=40)
            headings = [s.heading for s in sections]
            self.assertNotIn("Это комментарий в PowerShell, а не заголовок Markdown!", headings)
            self.assertIn("Быстрый старт", headings)

            quick = next(s for s in sections if s.heading == "Быстрый старт")
            self.assertEqual(quick.guide_kind, "book")
            self.assertEqual(quick.lang, "ru")
            self.assertEqual(len(quick.shard_code_blocks), 1)
            self.assertNotIn("[Оглавление]", quick.body_markdown)

            practice = next(s for s in sections if s.heading == "Практика и самопроверка")
            self.assertEqual(len(practice.qa_pairs), 2)
            self.assertIn("helper()", practice.qa_pairs[0].question)
            self.assertIn("локально по сигнатуре", practice.qa_pairs[0].answer)

    def test_idiom_file_detection_and_language_detection(self) -> None:
        self.assertEqual(detect_language("Привет мир hello"), "ru")
        self.assertEqual(detect_language("Pure English technical prose"), "en")

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            idiom_file = root / "docs" / "guides" / "cheatsheet" / "8_Idioms.md"
            idiom_file.parent.mkdir(parents=True)
            idiom_file.write_text(
                "## Роли конструкций\n\nИспользуйте `data` для открытых структур без методов, а `interface` для контрактов.\n",
                encoding="utf-8",
            )
            sections = parse_guide_file(idiom_file, root, "v0.2", min_section_chars=20)
            self.assertEqual(len(sections), 1)
            self.assertTrue(sections[0].is_idiom_section)
            self.assertEqual(sections[0].guide_kind, "cheatsheet")

    def test_cpt_chunker_preserves_code_fences(self) -> None:
        long_code = "```shard\n" + "\n".join(f"val x{i} = {i}" for i in range(40)) + "\n```"
        md = f"## Пример\n\nВведение с подробным описанием.\n\n{long_code}\n\nЗаключительный абзац текста."
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            doc = root / "docs" / "guides" / "intro" / "1_Intro.md"
            doc.parent.mkdir(parents=True)
            doc.write_text(md, encoding="utf-8")
            sections = parse_guide_file(doc, root, "v0.2", min_section_chars=20)
            chunks = build_cpt_chunks(sections, max_chunk_chars=220)
            self.assertGreaterEqual(len(chunks), 2)
            for chunk in chunks:
                self.assertEqual(chunk.text.count("```") % 2, 0, f"Broken fence in chunk:\n{chunk.text}")

    def test_strips_nav_links_with_brackets_and_handles_list_item_fences(self) -> None:
        md = """# Глава 5.3. Строки

> [← Глава 5.2. Индексация `[]`](2.md) · [Оглавление](../README.md)

## Практика

1. Вопрос один.

<details>
<summary>Ответ</summary>

1. ```shard
   val x = 1
   ```

</details>

> [← Глава 5.2. Индексация `[]`](2.md) · [Оглавление](../README.md)
"""
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            doc = root / "docs" / "guides" / "book" / "05" / "3_Strings.md"
            doc.parent.mkdir(parents=True)
            doc.write_text(md, encoding="utf-8")
            sections = parse_guide_file(doc, root, "v0.2", min_section_chars=10)
            for sec in sections:
                self.assertNotIn("Оглавление", sec.body_markdown)
                self.assertNotIn("← Глава", sec.body_markdown)
            qa_sec = next(s for s in sections if s.qa_pairs)
            self.assertIn("val x = 1", qa_sec.qa_pairs[0].answer)

    def test_numbered_qa_starting_immediately_with_fence(self) -> None:
        md = """## Практика

1. Вопрос один.
2. Вопрос два.

<details>
<summary>Ответы</summary>

1. Первый ответ текстом.
2. ```shard
   val x = 1
   ```

</details>
"""
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            doc = root / "docs" / "guides" / "book" / "04" / "1_Cap.md"
            doc.parent.mkdir(parents=True)
            doc.write_text(md, encoding="utf-8")
            sections = parse_guide_file(doc, root, "v0.2", min_section_chars=10)
            qa_sec = next(s for s in sections if s.qa_pairs)
            self.assertEqual(len(qa_sec.qa_pairs), 2)
            self.assertIn("val x = 1", qa_sec.qa_pairs[1].answer)


if __name__ == "__main__":
    unittest.main()
