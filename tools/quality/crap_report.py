#!/usr/bin/env python3
"""Compute CRAP (Change Risk Anti-Patterns) scores from Coverlet OpenCover and JaCoCo XML reports."""

from __future__ import annotations

import argparse
import json
import sys
import xml.etree.ElementTree as ET
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Iterable, Sequence


DEFAULT_JACOCO_PATH = Path("Shard.IntelliJ/build/reports/jacoco/test/jacocoTestReport.xml")
DEFAULT_TEST_RESULTS_DIR = Path("TestResults")


@dataclass(frozen=True)
class MethodMetric:
    """Normalized complexity, coverage, and CRAP metric for a single method."""

    source: str
    module: str
    name: str
    complexity: int
    coverage: float
    crap: float


@dataclass(frozen=True)
class SummaryStats:
    """Aggregated CRAP summary metrics across a set of methods."""

    total_methods: int
    count_ge_10: int
    count_ge_30: int
    count_ge_threshold: int
    max_crap: float
    avg_crap: float


def compute_crap(complexity: float, coverage: float) -> float:
    """Return CRAP(m) = comp(m)^2 * (1 - cov(m))^3 + comp(m), with coverage clamped to [0, 1]."""
    cov = max(0.0, min(1.0, float(coverage)))
    comp = float(complexity)
    return (comp ** 2) * ((1.0 - cov) ** 3) + comp


def _extract_opencover_coverage(method_elem: ET.Element) -> float:
    summary = method_elem.find("Summary")
    if summary is not None:
        num_seq = int(summary.attrib.get("numSequencePoints", "0"))
        if num_seq > 0:
            visited_seq = int(summary.attrib.get("visitedSequencePoints", "0"))
            return max(0.0, min(1.0, visited_seq / num_seq))

    raw_seq_cov = float(method_elem.attrib.get("sequenceCoverage", "0"))
    return max(0.0, min(1.0, raw_seq_cov / 100.0))


def parse_opencover_xml(xml_path: Path) -> list[MethodMetric]:
    """Parse Coverlet OpenCover XML into MethodMetric records."""
    tree = ET.parse(xml_path)
    root = tree.getroot()
    metrics: list[MethodMetric] = []

    for module_elem in root.findall(".//Module"):
        if "skippedDueTo" in module_elem.attrib:
            continue
        module_name = (module_elem.findtext("ModuleName") or "unknown").strip()

        for class_elem in module_elem.findall("./Classes/Class"):
            if "skippedDueTo" in class_elem.attrib:
                continue
            class_name = (class_elem.findtext("FullName") or "").strip()

            for method_elem in class_elem.findall("./Methods/Method"):
                if "skippedDueTo" in method_elem.attrib:
                    continue

                raw_comp = method_elem.attrib.get("cyclomaticComplexity")
                complexity = max(1, int(raw_comp)) if raw_comp is not None else 1
                coverage = _extract_opencover_coverage(method_elem)
                method_name = (method_elem.findtext("Name") or class_name or "<unknown>").strip()
                crap = compute_crap(complexity, coverage)

                metrics.append(
                    MethodMetric(
                        source="opencover",
                        module=module_name,
                        name=method_name,
                        complexity=complexity,
                        coverage=coverage,
                        crap=crap,
                    )
                )

    return metrics


def _extract_jacoco_counters(method_elem: ET.Element) -> dict[str, tuple[int, int]]:
    counters: dict[str, tuple[int, int]] = {}
    for counter in method_elem.findall("counter"):
        ctype = counter.attrib.get("type")
        if not ctype:
            continue
        missed = int(counter.attrib.get("missed", "0"))
        covered = int(counter.attrib.get("covered", "0"))
        counters[ctype] = (missed, covered)
    return counters


def _coverage_from_jacoco_counters(counters: dict[str, tuple[int, int]]) -> float:
    for counter_name in ("LINE", "INSTRUCTION", "BRANCH"):
        if counter_name in counters:
            missed, covered = counters[counter_name]
            total = missed + covered
            if total > 0:
                return max(0.0, min(1.0, covered / total))
    return 0.0


def parse_jacoco_xml(xml_path: Path) -> list[MethodMetric]:
    """Parse JaCoCo XML report into MethodMetric records."""
    tree = ET.parse(xml_path)
    root = tree.getroot()
    metrics: list[MethodMetric] = []

    for pkg_elem in root.findall("./package"):
        pkg_raw = pkg_elem.attrib.get("name", "")
        module_name = pkg_raw.replace("/", ".") if pkg_raw else "(default)"

        for class_elem in pkg_elem.findall("./class"):
            class_raw = class_elem.attrib.get("name", "")
            class_fqn = class_raw.replace("/", ".")

            for method_elem in class_elem.findall("./method"):
                counters = _extract_jacoco_counters(method_elem)
                comp_missed, comp_covered = counters.get("COMPLEXITY", (1, 0))
                complexity = max(1, comp_missed + comp_covered)
                coverage = _coverage_from_jacoco_counters(counters)

                m_name = method_elem.attrib.get("name", "<unknown>")
                m_desc = method_elem.attrib.get("desc", "")
                full_name = f"{class_fqn}::{m_name}{m_desc}" if class_fqn else f"{m_name}{m_desc}"
                crap = compute_crap(complexity, coverage)

                metrics.append(
                    MethodMetric(
                        source="jacoco",
                        module=module_name,
                        name=full_name,
                        complexity=complexity,
                        coverage=coverage,
                        crap=crap,
                    )
                )

    return metrics


def summarize_metrics(metrics: Sequence[MethodMetric], threshold: float) -> SummaryStats:
    """Compute summary statistics over a collection of MethodMetric records."""
    if not metrics:
        return SummaryStats(
            total_methods=0,
            count_ge_10=0,
            count_ge_30=0,
            count_ge_threshold=0,
            max_crap=0.0,
            avg_crap=0.0,
        )

    crap_values = [m.crap for m in metrics]
    return SummaryStats(
        total_methods=len(metrics),
        count_ge_10=sum(1 for v in crap_values if v >= 10.0),
        count_ge_30=sum(1 for v in crap_values if v >= 30.0),
        count_ge_threshold=sum(1 for v in crap_values if v >= threshold),
        max_crap=max(crap_values),
        avg_crap=sum(crap_values) / len(crap_values),
    )


def rank_metrics(metrics: Iterable[MethodMetric]) -> list[MethodMetric]:
    """Return methods sorted by CRAP descending, then complexity descending, then name."""
    return sorted(metrics, key=lambda m: (-m.crap, -m.complexity, m.name))


def discover_latest_opencover(search_root: Path) -> Path | None:
    """Find the most recently modified coverage.opencover.xml under search_root."""
    if not search_root.exists():
        return None
    candidates = list(search_root.rglob("coverage.opencover.xml"))
    if not candidates:
        return None
    return max(candidates, key=lambda p: p.stat().st_mtime)


def _format_summary_line(label: str, stats: SummaryStats, threshold: float) -> str:
    extra = ""
    if threshold not in (10.0, 30.0):
        extra = f", CRAP>={threshold:g}={stats.count_ge_threshold}"
    return (
        f"{label}: methods={stats.total_methods}, "
        f"CRAP>=10={stats.count_ge_10}, CRAP>=30={stats.count_ge_30}{extra}, "
        f"max={stats.max_crap:.2f}, avg={stats.avg_crap:.2f}"
    )


def format_text_report(
    metrics: Sequence[MethodMetric],
    sources_loaded: Sequence[str],
    sources_skipped: Sequence[str],
    threshold: float,
    top_n: int,
) -> str:
    """Render a human-readable CRAP report."""
    ranked = rank_metrics(metrics)
    overall = summarize_metrics(ranked, threshold)

    lines: list[str] = []
    lines.append("=== CRAP Score Report ===")
    lines.append("Formula: CRAP(m) = comp(m)^2 * (1 - cov(m))^3 + comp(m)")
    for src in sources_loaded:
        lines.append(f"Loaded : {src}")
    for msg in sources_skipped:
        lines.append(f"Skipped: {msg}")

    lines.append("")
    lines.append(_format_summary_line("Summary (all)", overall, threshold))

    by_source: dict[str, list[MethodMetric]] = {}
    for m in ranked:
        by_source.setdefault(m.source, []).append(m)
    if len(by_source) > 1:
        for src_name, src_metrics in sorted(by_source.items()):
            s = summarize_metrics(src_metrics, threshold)
            lines.append(_format_summary_line(f"  [{src_name}]", s, threshold))

    display_rows = ranked[:top_n] if top_n > 0 else []
    if display_rows:
        lines.append("")
        lines.append(f"Top {len(display_rows)} methods by CRAP:")
        lines.append(f"{'Rank':>4}  {'CRAP':>8}  {'Comp':>4}  {'Cov':>6}  {'Source':<9}  {'Module':<18}  Method")
        lines.append("-" * 100)
        for idx, m in enumerate(display_rows, start=1):
            lines.append(
                f"{idx:>4}  {m.crap:>8.2f}  {m.complexity:>4d}  {m.coverage * 100:>5.1f}%  "
                f"{m.source:<9}  {m.module:<18.18}  {m.name}"
            )

    return "\n".join(lines)


def build_json_payload(
    metrics: Sequence[MethodMetric],
    sources_loaded: Sequence[str],
    sources_skipped: Sequence[str],
    threshold: float,
    top_n: int,
) -> dict[str, object]:
    """Build a JSON-serializable report dictionary."""
    ranked = rank_metrics(metrics)
    overall = summarize_metrics(ranked, threshold)
    top_items = ranked[:top_n] if top_n > 0 else []
    return {
        "threshold": threshold,
        "sourcesLoaded": list(sources_loaded),
        "sourcesSkipped": list(sources_skipped),
        "summary": asdict(overall),
        "topMethods": [asdict(m) for m in top_items],
    }


def _parse_args(argv: Sequence[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Compute CRAP scores from Coverlet OpenCover and JaCoCo XML coverage reports."
    )
    parser.add_argument(
        "--opencover",
        action="append",
        default=[],
        help="Path to Coverlet coverage.opencover.xml (repeatable). If omitted, auto-discovers latest under TestResults/.",
    )
    parser.add_argument(
        "--jacoco",
        default=None,
        help=f"Path to JaCoCo XML report (optional; defaults to {DEFAULT_JACOCO_PATH} if present).",
    )
    parser.add_argument(
        "--module",
        default=None,
        help="Optional substring filter on module/package name.",
    )
    parser.add_argument(
        "--top",
        type=int,
        default=20,
        help="Number of top CRAP methods to display (default: 20).",
    )
    parser.add_argument(
        "--threshold",
        type=float,
        default=10.0,
        help="CRAP threshold for summary count and --fail-on-threshold (default: 10.0).",
    )
    parser.add_argument(
        "--fail-on-threshold",
        action="store_true",
        help="Exit with code 1 if any method has CRAP >= --threshold.",
    )
    parser.add_argument(
        "--json-out",
        default=None,
        help="Optional path to write full JSON report.",
    )
    parser.add_argument(
        "--format",
        choices=("text", "json"),
        default="text",
        help="Stdout output format (default: text).",
    )
    return parser.parse_args(argv)


def main(argv: Sequence[str] | None = None) -> int:
    args = _parse_args(argv)
    metrics: list[MethodMetric] = []
    sources_loaded: list[str] = []
    sources_skipped: list[str] = []

    opencover_paths: list[Path] = [Path(p) for p in args.opencover]
    if opencover_paths:
        for path in opencover_paths:
            if not path.is_file():
                print(f"Error: OpenCover XML not found: {path}", file=sys.stderr)
                return 2
            metrics.extend(parse_opencover_xml(path))
            sources_loaded.append(f"opencover ({path})")
    elif args.jacoco is None:
        discovered = discover_latest_opencover(DEFAULT_TEST_RESULTS_DIR)
        if discovered is not None:
            metrics.extend(parse_opencover_xml(discovered))
            sources_loaded.append(f"opencover ({discovered})")
        else:
            sources_skipped.append(f"opencover (none found under {DEFAULT_TEST_RESULTS_DIR}/)")

    if args.jacoco is not None:
        jacoco_path = Path(args.jacoco)
        if not jacoco_path.is_file():
            print(f"Error: JaCoCo XML not found: {jacoco_path}", file=sys.stderr)
            return 2
        metrics.extend(parse_jacoco_xml(jacoco_path))
        sources_loaded.append(f"jacoco ({jacoco_path})")
    elif DEFAULT_JACOCO_PATH.is_file():
        metrics.extend(parse_jacoco_xml(DEFAULT_JACOCO_PATH))
        sources_loaded.append(f"jacoco ({DEFAULT_JACOCO_PATH})")
    else:
        sources_skipped.append(f"jacoco ({DEFAULT_JACOCO_PATH} not found)")

    if not sources_loaded:
        print("Error: No coverage XML reports found to analyze.", file=sys.stderr)
        return 2

    if args.module:
        needle = args.module.lower()
        metrics = [m for m in metrics if needle in m.module.lower() or needle in m.name.lower()]

    payload = build_json_payload(metrics, sources_loaded, sources_skipped, args.threshold, args.top)
    if args.json_out:
        out_path = Path(args.json_out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps(payload, indent=2), encoding="utf-8")

    if args.format == "json":
        print(json.dumps(payload, indent=2))
    else:
        print(format_text_report(metrics, sources_loaded, sources_skipped, args.threshold, args.top))

    if args.fail_on_threshold:
        summary = summarize_metrics(metrics, args.threshold)
        if summary.count_ge_threshold > 0:
            print(
                f"\nCRAP threshold check failed: {summary.count_ge_threshold} method(s) "
                f"have CRAP >= {args.threshold:g}.",
                file=sys.stderr,
            )
            return 1

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
