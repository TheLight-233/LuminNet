"""Measure LuminNet TCP echo in separate client and server processes."""
import argparse
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import time

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
CLIENT = re.compile(r"^CLIENT ([\d.]+) ([\d.]+) ([\d.]+) (\d+) (\d+)", re.M)
SERVER = re.compile(r"^SERVER (\d+) (\d+)", re.M)


def available_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def measure(program, count, lanes, folder, audit):
    port = available_port()
    mode = "audit" if audit else "client"
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_gcServer="0")
    log_path = folder / "server.log"
    with log_path.open("wb") as log, subprocess.Popen(
        ["dotnet", program, "server", str(port)], cwd=folder, env=env,
        stdin=subprocess.PIPE, stdout=log, stderr=subprocess.STDOUT,
    ) as server:
        try:
            deadline = time.monotonic() + 20
            while True:
                try:
                    with socket.create_connection(("127.0.0.1", port), timeout=0.2):
                        break
                except OSError:
                    if server.poll() is not None or time.monotonic() >= deadline:
                        raise RuntimeError(log_path.read_text(errors="replace")[-4000:])
                    time.sleep(0.05)

            result = subprocess.run(
                ["dotnet", program, mode, str(port), str(count), str(lanes)],
                cwd=folder, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                timeout=max(90, count / 100), text=True, errors="replace",
            )
            server_text = log_path.read_text(errors="replace")
            client_row = CLIENT.search(result.stdout)
            server_row = SERVER.search(server_text)
            if result.returncode or not client_row or not server_row:
                raise RuntimeError(result.stdout[-3000:] + server_text[-3500:])

            ops, p50, p99, client_bytes, client_gen0 = client_row.groups()
            server_bytes, server_gen0 = server_row.groups()
            return dict(rpc_s=float(ops), p50_us=float(p50), p99_us=float(p99),
                        client_bytes=int(client_bytes), server_bytes=int(server_bytes),
                        client_gen0=int(client_gen0), server_gen0=int(server_gen0))
        finally:
            if server.poll() is None:
                server.kill()
            server.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--count", type=int, default=10_000)
    parser.add_argument("--lanes", type=int, nargs="+", default=[1, 32])
    parser.add_argument("--rounds", type=int, default=3)
    parser.add_argument("--before", type=Path, help="archived LuminNet benchmark Lumin.dll")
    parser.add_argument("--prebuilt", type=Path, help="path to an already built current Lumin.dll")
    parser.add_argument("--audit", action="store_true", help="continuous allocation window with preallocated lane storage")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if min(args.count, args.rounds, *args.lanes) <= 0 or len(set(args.lanes)) != len(args.lanes):
        parser.error("use positive measurement sizes and distinct concurrency levels")
    if args.audit and args.before:
        parser.error("--audit measures one build at a time")
    for binary in (args.before, args.prebuilt):
        if binary and not binary.is_file():
            parser.error(f"benchmark executable not found: {binary}")

    with tempfile.TemporaryDirectory() as temporary:
        folder = Path(temporary)
        if args.prebuilt:
            current = args.prebuilt.resolve()
        else:
            build = folder / "lumin"
            subprocess.run(["dotnet", "build", HERE / "Lumin/Lumin.csproj", "-c", "Release",
                            "--no-incremental", "-o", build], cwd=ROOT, check=True)
            current = build / "Lumin.dll"

        builds = [("LuminNet", current)]
        if args.before:
            builds.insert(0, ("LuminNet-before", args.before.resolve()))
        if args.output:
            args.output.parent.mkdir(parents=True, exist_ok=True)
        rows = []
        failed = False
        for round_index in range(args.rounds):
            start = round_index % len(builds)
            for lanes in args.lanes:
                for version, program in builds[start:] + builds[:start]:
                    row = dict(round=round_index + 1, framework=version, count=args.count, lanes=lanes)
                    try:
                        row.update(measure(program, args.count, lanes, folder, args.audit))
                    except subprocess.TimeoutExpired as error:
                        failed = True
                        row.update(status="timeout", timeout_s=error.timeout)
                    except RuntimeError as error:
                        failed = True
                        row.update(status="failed", reason=str(error))
                    if args.audit:
                        row["mode"] = "continuous-single-lane" if lanes == 1 else "continuous-batched-window"
                    rows.append(row)
                    print(json.dumps(row), flush=True)
                    if args.output:
                        args.output.write_text(json.dumps(rows, indent=2) + "\n", encoding="utf-8")
        return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())
