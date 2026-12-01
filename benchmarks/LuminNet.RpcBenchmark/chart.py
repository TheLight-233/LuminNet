"""Render the README charts from the recorded LuminNet-only TCP runs."""
import argparse
from collections import defaultdict
from html import escape
import json
from math import ceil, isfinite
from pathlib import Path
from statistics import median

HERE = Path(__file__).resolve().parent
THEMES = {
    "light": ("#ffffff", "#f6f8fa", "#d0d7de", "#1f2328", "#57606a", "#0969da"),
    "dark": ("#0d1117", "#161b22", "#30363d", "#f0f6fc", "#9ca8b5", "#58a6ff"),
}
METRICS = (
    ("rpc_s", "TCP echo throughput", "RPC/s · higher is better", 10_000, ",.0f"),
    ("p99_us", "TCP echo P99 latency", "µs · lower is better", 400, ",.1f"),
)


def summarize(records):
    runs = defaultdict(list)
    rounds = defaultdict(set)
    counts = set()
    for record in records:
        if record["framework"] == "LuminNet-before":
            continue
        if record["framework"] != "LuminNet":
            raise ValueError("The README benchmark accepts LuminNet measurements.")
        lane, round_id = record["lanes"], record["round"]
        if not isinstance(lane, int) or lane < 1 or not isinstance(round_id, int) or round_id < 1:
            raise ValueError(f"Invalid benchmark coordinates: {lane}, {round_id}")
        if round_id in rounds[lane]:
            raise ValueError(f"Duplicate benchmark round {round_id} for {lane} in-flight calls.")
        rounds[lane].add(round_id)
        counts.add(record["count"])
        for metric, *_ in METRICS:
            value = record[metric]
            if not isfinite(value) or value <= 0:
                raise ValueError(f"Round {round_id} has invalid {metric}: {value}")
            runs[(lane, metric)].append(value)

    lanes = sorted(rounds)
    if not lanes or len(counts) != 1 or any(rounds[lane] != rounds[lanes[0]] for lane in lanes):
        raise ValueError("Expected the same reply count and round IDs for each concurrency level.")
    return lanes, {key: median(values) for key, values in runs.items()}


def render(lanes, values, colors):
    background, panel, border, text, muted, series = colors
    height = 135 + 62 * len(lanes)
    parts = [
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 960 {height}" role="img" aria-labelledby="title desc">',
        '<title id="title">LuminNet TCP echo benchmark</title>',
        '<desc id="desc">Median LuminNet throughput and P99 round trip latency by concurrent in-flight requests.</desc>',
        '<style>text{font-family:system-ui,-apple-system,"Segoe UI",sans-serif;font-variant-numeric:tabular-nums}</style>',
        f'<rect width="960" height="{height}" rx="12" fill="{background}"/>',
    ]

    def label(x, y, content, size=14, fill=text, weight=400, anchor="start"):
        parts.append(f'<text x="{x}" y="{y}" font-size="{size}" font-weight="{weight}" fill="{fill}" '
                     f'text-anchor="{anchor}">{escape(content)}</text>')

    def rect(x, y, width, block_height, fill, radius):
        parts.append(f'<rect x="{x}" y="{y}" width="{width:.2f}" height="{block_height}" rx="{radius}" fill="{fill}"/>')

    for panel_id, (metric, title, unit, tick, precision) in enumerate(METRICS):
        x = 12 + panel_id * 474
        peak = max(values[(lane, metric)] for lane in lanes)
        maximum = ceil(peak / tick) * tick
        parts.append(f'<rect x="{x}" y="10" width="462" height="{height - 53}" rx="10" fill="{panel}" stroke="{border}"/>')
        label(x + 20, 42, title, size=20, weight=650)
        label(x + 20, 64, unit, size=13, fill=muted)
        width = 306
        for index, lane in enumerate(lanes):
            y = 84 + index * 62
            value = values[(lane, metric)]
            label(x + 20, y + 13, f"{lane} in flight", size=13, weight=600)
            rect(x + 20, y + 24, width, 16, border, 4)
            rect(x + 20, y + 24, value / maximum * width, 16, series, 4)
            label(x + 440, y + 37, format(value, precision), anchor="end", weight=600)

    label(32, height - 16, "LuminNet", size=14, weight=650)
    label(932, height - 16, "Separate processes · Windows x64", size=13, fill=muted, anchor="end")
    return "\n".join([*parts, "</svg>", ""])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, default=HERE / "service-tcp-windows-x64.json")
    parser.add_argument("--output-dir", type=Path, default=HERE.parents[1] / "docs/assets/benchmarks")
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    lanes, values = summarize(json.loads(args.input.read_text(encoding="utf-8-sig")))
    if not args.check:
        args.output_dir.mkdir(parents=True, exist_ok=True)
    for theme, colors in THEMES.items():
        path = args.output_dir / f"tcp-echo-{theme}.svg"
        svg = render(lanes, values, colors)
        if args.check:
            if not path.is_file() or path.read_text(encoding="utf-8") != svg:
                parser.exit(1, f"Chart is missing or stale: {path}\n")
        else:
            path.write_text(svg, encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
