from __future__ import annotations
import json
import sys
import tempfile
import unittest
from pathlib import Path
from runner.execute import TaskError, execute_one, load_task, resolve_inside


class RunnerTests(unittest.TestCase):
    def test_rejects_path_outside_checkout(self):
        with tempfile.TemporaryDirectory() as root, tempfile.TemporaryDirectory() as outside:
            with self.assertRaises(TaskError):
                resolve_inside(Path(root), str(Path(outside) / "secret.txt"))

    def test_rejects_absolute_manifest_paths(self):
        with tempfile.TemporaryDirectory() as root:
            with self.assertRaises(TaskError):
                resolve_inside(Path(root), str(Path(root) / "task.json"))

    def test_rejects_invalid_command_manifest(self):
        with tempfile.TemporaryDirectory() as root:
            manifest = Path(root) / "task.json"
            manifest.write_text(json.dumps({
                "version": 1, "commands": [{"name": "bad", "argv": "python -V"}]
            }), encoding="utf-8")
            with self.assertRaises(TaskError):
                load_task(Path(root), "task.json")

    def test_executes_argument_array_without_shell(self):
        with tempfile.TemporaryDirectory() as root:
            result = execute_one(Path(root), {
                "name": "python smoke test", "argv": [sys.executable, "-c", "print('runner-ok')"],
                "cwd": ".", "timeout_seconds": 15,
            })
            self.assertEqual(result["exit_code"], 0)
            self.assertEqual(result["stdout"].strip(), "runner-ok")

    def test_returns_nonzero_exit_code(self):
        with tempfile.TemporaryDirectory() as root:
            result = execute_one(Path(root), {
                "name": "expected failure", "argv": [sys.executable, "-c", "raise SystemExit(7)"],
                "cwd": ".", "timeout_seconds": 15,
            })
            self.assertEqual(result["exit_code"], 7)

    def test_loads_valid_task_manifest(self):
        with tempfile.TemporaryDirectory() as root:
            manifest = Path(root) / "task.json"
            manifest.write_text(json.dumps({
                "version": 1,
                "commands": [{
                    "name": "python version", "argv": [sys.executable, "--version"],
                    "cwd": ".", "timeout_seconds": 15,
                }],
            }), encoding="utf-8")
            tasks = load_task(Path(root), "task.json")
            self.assertEqual(len(tasks), 1)
            self.assertEqual(tasks[0]["name"], "python version")


if __name__ == "__main__":
    unittest.main(verbosity=2)
