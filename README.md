# RunaCast Windows Installer & WASAPI Audio Helper

Official open-source Windows binaries for **[RunaCast](https://runacast.pages.dev)** — the high-framerate P2P WebRTC screen-sharing and watch-party platform for Discord/Vencord.

This repository contains 100% of the source code used to build and release our Windows executables via reproducible GitHub Actions workflows:

| Binary | Language | Source | Purpose |
|---|---|---|---|
| **`RunaCast-Instalador.exe`** | C# (.NET Framework 4.x) | [`installer-win/`](installer-win/) | Universal Windows installer/updater for the RunaCast Vencord plugin across Discord Stable, PTB, Canary, and Vesktop (`asInvoker`, no admin elevation required). |
| **`runacast-audio.exe`** | Rust (`windows` crate) | [`runacast-audio/`](runacast-audio/) | Low-latency Windows WASAPI process-loopback stereo audio capture helper (100% offline, zero network access). |

---

## Building from Source (Windows)

### 1. `RunaCast-Instalador.exe`

Requires Windows with `.NET Framework 4.8` (`csc.exe`, preinstalled on Windows 10/11).

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer-win\build.ps1 -Force -OutExe .\dist\RunaCast-Instalador.exe
.\dist\RunaCast-Instalador.exe --self-test
```

### 2. `runacast-audio.exe`

Requires Rust stable (`rustup` / `cargo`).

```powershell
cargo build --manifest-path .\runacast-audio\Cargo.toml --release --locked
```

The compiled executable is generated at `runacast-audio\target\release\runacast-audio.exe`.

---

## Uninstalling

- **GUI:** Run `RunaCast-Instalador.exe` and click **Desinstalar** (Uninstall) to cleanly remove the RunaCast plugin, Vencord patch, and optional startup entry while restoring vanilla Discord/Vesktop.
- **CLI:** Run `RunaCast-Instalador.exe --uninstall`.
- `runacast-audio.exe` is a standalone portable helper with no registry entries or background services; removing the RunaCast plugin directory removes it completely.

---

## Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **Scope:** Only `RunaCast-Instalador.exe` and `runacast-audio.exe` compiled from this repository on GitHub-hosted `windows-latest` runners are signed.
- **Privacy:** Neither binary collects or transmits personal data or telemetry. `RunaCast-Instalador.exe` only downloads SHA-256 verified release assets from `https://runacast.pages.dev`, and `runacast-audio.exe` makes zero network connections.
- **Governance & Verification:** See [`CODE_SIGNING_POLICY.md`](CODE_SIGNING_POLICY.md) for team roles (Committers, Reviewers, Approvers), manual release approval rules, and Authenticode verification instructions.

---

## License

Released under the [MIT License](LICENSE).
