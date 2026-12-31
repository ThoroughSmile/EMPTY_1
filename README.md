# EMPTY_1

EMPTY_1 is a GitHub-backed development executor designed for ChatGPT Free in the browser.

ChatGPT remains the coordinator. ChatGPT uses the connected GitHub integration to inspect repositories, edit files, create commits, and read GitHub Actions results. GitHub-hosted Windows and Linux runners execute requested commands and return logs and downloadable result artifacts. No second AI model is required.

## Why this design

- ChatGPT Free in the browser cannot connect to a custom local MCP server.
- The GitHub integration is already available in this ChatGPT conversation.
- GitHub Actions executes code on hosted Windows and Linux runners.
- Standard hosted runners are free for public repositories.
- No local server, network port, PowerShell session, or secondary model is required.

This is remote hosted execution, not access to files or programs on the user's PC. It cannot inspect local folders, use local GPU hardware, interact with local applications, or access local-only data.

## Capabilities

- Direct repository inspection and editing through GitHub.
- Windows and Linux command execution in clean hosted runners.
- Build and test execution from a JSON task manifest.
- Captured output, exit codes, timeouts, and elapsed time.
- Downloadable result artifacts and GitHub Actions logs.
- An inspect, edit, execute, diagnose, correct, and verify loop coordinated by ChatGPT.

## Use EMPTY_1 in another repository

1. Add a task manifest at .empty1/task.json. Start with the example in this repository.
2. Add this caller workflow under .github/workflows/empty1.yml:

       name: EMPTY_1 verification
       on:
         push:
           branches: [main]
       permissions:
         contents: read
       jobs:
         execute:
           uses: ThoroughSmile/EMPTY_1/.github/workflows/hosted-runner.yml@free-plan-browser
           with:
             task_file: .empty1/task.json
             python_version: "3.12"

3. Commit the workflow and task manifest. The push triggers Windows and Linux execution.
4. ChatGPT retrieves the run status, logs, and artifacts through GitHub.

The caller repository must allow GitHub Actions. Public repositories can use standard hosted runners without consuming paid minutes.

## Task manifest

A version-1 task manifest contains 1–20 commands. Each command has a name, an argv argument array, a working directory relative to the checked-out repository, and a timeout.

Commands use argument-array execution (shell=False); shell syntax is not interpreted unless a shell is explicitly invoked as the executable. Working directories must remain inside the checked-out repository. Commands execute on ephemeral GitHub-hosted machines, not the user's computer.

Do not add passwords, API keys, or other secrets to task manifests or repository files. The reusable workflow has read-only repository permissions and does not pass a repository write token to task commands. Review commands that install software, access the network, delete files, or have external effects.

## Source layout

- runner/execute.py: manifest validation and command execution.
- .github/workflows/hosted-runner.yml: reusable GitHub Actions workflow.
- .github/workflows/verify.yml: self-test caller workflow.
- .empty1/task.json: self-test task manifest.
- tests/: runner tests.
- examples/: sample application.
