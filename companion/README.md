# WinDirStat AI Companion

This directory contains the loopback `.NET 10` agent server, Ollama setup utility, embedded web UI, and automated tests for the unofficial WinDirStat AI Disk Assistant fork.

Modifications Copyright © 2026 parm2006.

This source is part of the combined project distributed under GNU GPL version 2 only. See the repository [license](../LICENSE.md), [notices](../NOTICE.md), [privacy disclosure](../PRIVACY.md), and [AI safety limits](../AI_SAFETY.md).

## Architecture (V5.3)

- **Embedded host (`windirstat/Controls/AiAgentPane.cpp`):** Hosts a WebView2 chat panel inside `WinDirStat` and manages the companion backend via a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) with coalescing WinHTTP context updates.
- **Loopback agent server (`DiskAssistant.exe --server`):** Serves the embedded WebView2 UI and HTTP/SSE API strictly on `127.0.0.1` using an ephemeral session token verified with constant-time `CryptographicOperations.FixedTimeEquals` (`X-Wds-Token`).
- **Providers & privacy:** Supports offline local Ollama or BYOK cloud providers (Gemini, OpenAI, Anthropic, Groq, OpenRouter, or custom OpenAI-compatible endpoints). API keys are encrypted locally with Windows DPAPI (`DpapiSecretProtector`), and `MetadataRedactor` scrubs usernames, machine names, UNC hostnames, emails, non-loopback IPs, and secret-like tokens before cloud requests (restoring `<USER>`, `<MACHINE>`, and `<HOST>` placeholders on tool calls, including JSON-escaped forms).
- **Deterministic safety boundary:** Pairs a zero-LLM known-path knowledge base (`KnownPathKnowledgeBase`) and bounded `20`-child / `1 MiB` JSON IPC (`SelectionContextReader`) with `FOF_ALLOWUNDO` Recycle-Bin-only execution, the `VerifiedCommands` allowlist, strict `IsProtectedPath` checks (blocking OS directories, root drives, UNC/device paths, and relative/rooted traversal), and `IsCatastrophicCommand` blocking (including direct subpaths under `Windows`, `Program Files`, and `System32`).
