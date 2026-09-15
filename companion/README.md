# WinDirStat AI Companion

This directory contains the local WPF assistant, Ollama setup wizard, and automated tests for the unofficial WinDirStat AI Disk Assistant fork.

Modifications Copyright © 2026 parm2006.

This source is part of the combined project distributed under GNU GPL version 2 only. See the repository [license](../LICENSE.md), [notices](../NOTICE.md), [privacy disclosure](../PRIVACY.md), and [AI safety limits](../AI_SAFETY.md).

The companion receives selection metadata from WinDirStat through a temporary JSON context file. It deletes that file after reading it and sends the metadata to the configured Ollama-compatible endpoint. It does not automatically delete files.
