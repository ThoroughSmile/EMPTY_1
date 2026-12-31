from __future__ import annotations
import json
import os
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

MAX_TASK_BYTES = 128_000
MAX_COMMANDS = 20
MAX_TIMEOUT_SECONDS = 600
MAX_CAPTURE_BYTES = 128_000


class TaskError(ValueError):
    pass


def resolve_inside(root: Path, value: str) -> Path:
    if not isinstance(value, str) or not value.strip():
        raise TaskError("A non-empty relative path is required.")
    candidate = Path(value)
    if candidate.is_absolute():
        raise TaskError("Absolute paths are not allowed in task manifests.")
    resolved = (root / candidate).resolve()
    try:
        resolved.relative_to(root.resolve())
    except ValueError as exc:
        raise TaskError(f"Path escapes the checked-out repository: {value}") from exc
    return resolved


def load_task(root: Path, task_path: str) -> list[dict[str, Any]]:
    path = resolve_inside(root, task_path)
    if not path.is_file():
        raise TaskError(f"Task manifest does not exist: {task_path}")
    raw = path.read_bytes()
    if len(raw) > MAX_TASK_BYTES:
        raise TaskError("Task manifest exceeds the 128 KB limit.")
    try:
        data = json.loads(raw.decode("utf-8-sig"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise TaskError(f"Task manifest is not valid UTF-8 JSON: {exc}") from exc
    if not isinstance(data, dict) or data.get("version") != 1:
        raise TaskError("Task manifest must be an object with version: 1.")
    commands = data.get("commands")
    if not isinstance(commands, list) or not commands or len(commands) > MAX_COMMANDS:
        raise TaskError(f"Task manifest must contain 1 to {MAX_COMMANDS} commands.")

    normalized = []
    for index, command in enumerate(commands, start=1):
        if not isinstance(command, dict):
            raise TaskError(f"Command {index} must be an object.")
        name = command.get("name", f"command-{index}")
        argv = command.get("argv")
        if not isinstance(name, str) or not name.strip():
            raise TaskError(f"Command {index} has an invalid name.")
        if not isinstance(argv, list) or not argv or not all(isinstance(arg, str) for arg in argv):
            raise TaskError(f"Command {index} argv must be a non-empty array of strings.")
        if not argv[0].strip():
            raise TaskError(f"Command {index} executable cannot be empty.")
        cwd = command.get("cwd", ".")
        resolve_inside(root, cwd)
        timeout = command.get("timeout_seconds", 120)
        if isinstance(timeout, bool) or not isinstance(timeout, int) or not 1 <= timeout <= MAX_TIMEOUT_SECONDS:
            raise TaskError(f"Command {index} timeout_seconds must be between 1 and {MAX_TIMEOUT_SECONDS}.")
        normalized.append({"name": name, "argv": argv, "cwd": cwd, "timeout_seconds": timeout})
    return normalized


def clipped_text(value: str) -> str:
    encoded = value.encode("utf-8", errors="replace")
    if len(encoded) <= MAX_CAPTURE_BYTES:
        return value
    return encoded[:MAX_CAPTURE_BYTES].decode("utf-8", errors="replace") + "\n...[output truncated]"


def execute_one(root: Path, command: dict[str, Any]) -> dict[str, Any]:
    cwd = resolve_inside(root, command["cwd"])
    if not cwd.is_dir():
        raise TaskError(f"Working directory is not a directory: {command['cwd']}")
    started = time.monotonic()
    result: dict[str, Any] = {
        "name": command["name"], "argv": command["argv"], "cwd": str(cwd.relative_to(root)),
        "timeout_seconds": command["timeout_seconds"], "exit_code": None, "timed_out": False,
        "duration_seconds": None, "stdout": "", "stderr": "",
    }
    try:
        completed = subprocess.run(
            command["argv"], cwd=str(cwd), stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
            encoding="utf-8", errors="replace", timeout=command["timeout_seconds"],
            shell=False, check=False,
        )
        result["exit_code"] = completed.returncode
        result["stdout"] = clipped_text(completed.stdout)
        result["stderr"] = clipped_text(completed.stderr)
    except subprocess.TimeoutExpired as exc:
        result["timed_out"] = True
        result["exit_code"] = 124
        stdout = exc.stdout or ""
        stderr = exc.stderr or ""
        if isinstance(stdout, bytes):
            stdout = stdout.decode("utf-8", errors="replace")
        if isinstance(stderr, bytes):
            stderr = stderr.decode("utf-8", errors="replace")
        result["stdout"] = clipped_text(stdout)
        result["stderr"] = clipped_text(stderr)
    except OSError as exc:
        result["exit_code"] = 127
        result["stderr"] = str(exc)
    result["duration_seconds"] = round(time.monotonic() - started, 3)
    return result


def write_results(output_dir: Path, results: dict[str, Any]) -> None:
    output_dir.mkdir(parents=True, exist_ok=True)
    (output_dir / "results.json").write_text(
        json.dumps(results, indent=2, ensure_ascii=False), encoding="utf-8"
    )
    lines = [
        "# EMPTY_1 execution results", "",
        f"Overall: {'PASS' if results['success'] else 'FAIL'}",
        f"Operating system: {results['platform']}",
        f"Commands: {len(results['commands'])}", "",
    ]
    for item in results["commands"]:
        status = "PASS" if item["exit_code"] == 0 and not item["timed_out"] else "FAIL"
        lines.extend([
            f"## {status}: {item['name']}",
            f"Exit code: {item['exit_code']}",
            f"Duration: {item['duration_seconds']} seconds",
            f"Working directory: {item['cwd']}",
            f"Command: {json.dumps(item['argv'], ensure_ascii=False)}",
            "stdout:", item["stdout"], "stderr:", item["stderr"], "",
        ])
    (output_dir / "results.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> int:
    root = Path.cwd().resolve()
    task_path = os.environ.get("EMPTY1_TASK_FILE", ".empty1/task.json")
    output_path = os.environ.get("EMPTY1_RESULTS_DIR", ".empty1-results")
    output_dir = None
    try:
        output_dir = resolve_inside(root, output_path)
        commands = load_task(root, task_path)
        results = []
        for command in commands:
            print(f"::group::EMPTY_1: {command['name']}", flush=True)
            result = execute_one(root, command)
            results.append(result)
            if result["stdout"]:
                print(result["stdout"], end="" if result["stdout"].endswith("\n") else "\n")
            if result["stderr"]:
                print(result["stderr"], file=sys.stderr, end="" if result["stderr"].endswith("\n") else "\n")
            passed = result["exit_code"] == 0 and not result["timed_out"]
            print(f"EMPTY1_RESULT name={command['name']} exit_code={result['exit_code']} timed_out={result['timed_out']} duration={result['duration_seconds']}s")
            print("::endgroup::", flush=True)
            if not passed:
                break
        payload = {
            "success": all(item["exit_code"] == 0 and not item["timed_out"] for item in results),
            "platform": sys.platform, "python": sys.version, "commands": results,
        }
        write_results(output_dir, payload)
        print(f"Results written to {output_dir.relative_to(root).as_posix()}/")
        return 0 if payload["success"] and len(results) == len(commands) else 1
    except Exception as exc:
        try:
            if output_dir is None:
                output_dir = resolve_inside(root, output_path)
            write_results(output_dir, {
                "success": False, "platform": sys.platform, "python": sys.version,
                "error": f"{type(exc).__name__}: {exc}", "commands": [],
            })
        except Exception:
            pass
        print(f"EMPTY1_ERROR: {type(exc).__name__}: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
