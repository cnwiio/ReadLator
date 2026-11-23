---
trigger: always_on
description: Strict workspace boundary, read-only outside workspace, zero-secret-access, no destructive/system commands, and interactive ask_question appeal flow.
---

# Workspace & Command Safety Rules

Follow these rules strictly on every turn, including when invoking subagents or scripts.

## 1. Stay Inside the Workspace
- Perform all file creation, editing, renaming, and project work strictly inside the active workspace root.
- **Never** use parent-directory traversal (`../`, `..\`), symlinks, directory junctions, or shortcuts to escape outside the workspace.
- Antigravity's built-in artifact/scratch directory (`<appDataDir>/brain/<conversation-id>`) may be used only for conversation artifacts/scratch files when needed by the workflow.

## 2. Read-Only Outside Workspace & Hard Ban on Secrets
- **Outside the workspace**: Strictly **read-only**. Never create, edit, move, or delete files outside the workspace without an approved appeal.
  - Standard read-only inspection and project-sanctioned tooling already required by workspace rules (e.g., `dotnet restore`/`build`/`test` reading NuGet caches, or `graphify` CLI defined in `.agents/rules/`) are permitted.
  - Any other command that writes outside the workspace or uses `BypassSandbox: true` requires an appeal first.
- **Hard Ban on Secrets & Keys (Non-Appealable)**: **Never** read, print, search, or access password, key, or credential files **anywhere** (both inside and outside the workspace).
  - Forbidden targets include: `.env`, `.env.*` (except safe templates like `.env.example` or `.env.template`), `.ssh/`, `*.pem`, `*.key`, `id_rsa*`, `id_ed25519*`, `.aws/`, `.npmrc`, `.pypirc`, `credentials*`, `secrets*`, and API key/keystore files.
  - Do **not** even appeal to read these files — ask the user to inspect or share non-sensitive details themselves.

## 3. No External System Changes or Bulk-Destructive Commands
- **External system**: Never install applications or global packages (`winget`, `choco`, `scoop`, `npm -g`, `pip install`, `uv tool install`), modify OS/system config, edit Windows Registry, persistent `PATH`/environment variables, scheduled tasks, or services.
- **Bulk/destructive project commands**: Never run bulk-delete or history-wiping commands, including:
  - `rm -rf`, `Remove-Item -Recurse`, `del /s`, `rmdir /s`
  - `git reset --hard`, `git clean -fd` / `-fdx`, `git checkout -- .`, `git restore .`, `git push --force`
- Allowed routine project commands: `dotnet restore`, `dotnet build`, `dotnet test`, local `git add`/`git commit` (never `git push` unless explicitly requested), and deleting 1–2 specific task-created files inside the workspace. Anything broader requires an appeal first.

## 4. Mandatory Appeal Process ("ยื่นอุทร") Before Violating Rules 1, 2 (Write), or 3
If a task genuinely requires an action or command restricted by Rules 1, 2 (non-secret external write), or 3:
1. **Stop before executing** (never run first and apologize afterward).
2. Call `ask_question` (interactive button prompt) containing all 3 required details in Thai:
   - **1. Command / การดำเนินการที่อยากใช้:** exact command or file operation
   - **2. สิ่งที่ทำได้ / ผลกระทบ:** what it modifies, deletes, or accesses
   - **3. สาเหตุที่ต้องใช้:** why it is necessary and why a safer in-workspace alternative is insufficient
3. Always provide these 4 clickable options:
   - `อนุมัติเฉพาะครั้งนี้ (Allow once)`
   - `อนุมัติเฉพาะงาน/Session นี้ (Allow for this session)`
   - `แก้คำสั่งเป็นแบบที่ปลอดภัยกว่าให้ดูแทน (Suggest safer alternative)`
   - `ไม่อนุมัติ / ให้หาทางเลือกอื่นแทน (Deny & find alternative)`
4. Wait for the user's choice:
   - **Allow once**: Run only the exact approved command once.
   - **Allow for this session**: Permitted only for that scoped need within the current conversation.
   - **Suggest safer alternative**: Propose a safer command/approach without running the restricted one.
   - **Deny**: Do not execute; find an alternative within the rules or report the block.
