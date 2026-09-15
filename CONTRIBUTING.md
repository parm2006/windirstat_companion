# Contributing

Thank you for improving this unofficial WinDirStat AI companion fork.

## Before opening a change

- Use a focused branch and keep each pull request limited to one coherent change.
- Preserve existing copyright, license, and third-party notices.
- Do not commit secrets, personal filesystem paths, model files, build outputs, settings, chat logs, or agent artifacts.
- Add or update tests for behavior changes.
- Keep AI-generated cleanup advice subordinate to deterministic safety rules.

Run the companion checks from the repository root:

```powershell
& "C:\Program Files\dotnet\dotnet.exe" test companion\DiskAssistant.Tests\DiskAssistant.Tests.csproj -c Release
& "C:\Program Files\dotnet\dotnet.exe" build companion\DiskAssistant.Setup\DiskAssistant.Setup.csproj -c Release
```

Native WinDirStat requires Visual Studio with the Desktop development with C++ workload and an appropriate Windows SDK.

## Contribution license

By submitting a contribution, you agree to license it under GNU GPL version 2 only, the repository's project license. You confirm that you have the right to submit the work and that it does not knowingly include incompatible third-party material.

Report vulnerabilities privately as described in [SECURITY.md](SECURITY.md). By participating, you agree to follow [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).
