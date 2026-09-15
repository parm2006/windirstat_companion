# Security Policy

## Supported versions

Security fixes are provided for the latest published WinDirStat AI Disk Assistant release and the current `master` branch when practical. Older builds may not receive fixes.

## Report a vulnerability privately

Do not open a public issue for an undisclosed vulnerability. Use this repository's [private vulnerability reporting form](https://github.com/parm2006/windirstat_companion/security/advisories/new).

Include the affected version, reproduction steps, expected impact, and any suggested mitigation. Remove personal files, credentials, API keys, and private filesystem paths from screenshots and logs.

The maintainer will review reports as time permits. This volunteer project does not promise a response or remediation deadline. Please allow a reasonable period for investigation before public disclosure.

## Security scope

Relevant reports include unsafe file operations, command or argument injection, insecure temporary-file handling, exposure of filesystem metadata, bypasses of deletion-safety boundaries, and dependency vulnerabilities that affect the distributed application.

Model inaccuracies without a software security impact belong in a normal issue. See [AI_SAFETY.md](AI_SAFETY.md) for the model-output boundary.
