<p align="center">
  <img src="docs/assets/runacast-installer_header.png" alt="RunaCast Installer — Open-source Windows installer & low-latency Rust WASAPI audio helper" width="100%" />
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-38BDF8?style=flat-square" alt="License: MIT" /></a>
  <img src="https://img.shields.io/badge/installer-.NET%204.8%20C%23-2563EB?style=flat-square" alt=".NET 4.8 C#" />
  <img src="https://img.shields.io/badge/audio%20helper-Rust%20WASAPI-F97316?style=flat-square&logo=rust&logoColor=white" alt="Rust WASAPI" />
  <img src="https://img.shields.io/badge/stream-1440p%2060fps%20WebRTC-34D399?style=flat-square" alt="1440p 60fps WebRTC" />
  <a href="CODE_SIGNING_POLICY.md"><img src="https://img.shields.io/badge/signing-SignPath%20Foundation-10B981?style=flat-square" alt="SignPath Foundation" /></a>
</p>

---

# RunaCast Windows Installer & WASAPI Audio Helper

Official open-source Windows binaries for **[RunaCast](https://runacast.pages.dev)** — the high-framerate `1440p / 60fps` P2P WebRTC screen-sharing and watch-party platform for Discord/Vencord with echo-cancelled WASAPI audio capture.

<p align="center">
  <img src="docs/assets/runacast_preview.png" alt="RunaCast Storefront — 1440p 60fps P2P WebRTC Streaming for Discord" width="100%" />
</p>

---

## Reproducible Windows Binaries

This repository contains 100% of the source code used to build and release our Windows executables via reproducible GitHub Actions workflows (`windows-latest` + SHA-256 checksums):

| Binary | Language | Source | Purpose |
| :--- | :--- | :--- | :--- |
| **`RunaCast-Instalador.exe`** | C# (`.NET Framework 4.x`) | [`installer-win/`](installer-win/) | Universal Windows installer/updater for the RunaCast Vencord plugin across Discord Stable, PTB, Canary, and Vesktop (`asInvoker`, zero admin elevation required, automated ASAR/OpenAsar guard + `--self-test`). |
| **`runacast-audio.exe`** | Rust (`windows` crate) | [`runacast-audio/`](runacast-audio/) | Low-latency Windows WASAPI process-loopback stereo audio capture helper with MMCSS priority and soft limiter (100% offline, zero network access). |

---

## Quick Install & Verification

1. Download the latest `RunaCast-Instalador.exe` from **[runacast.pages.dev](https://runacast.pages.dev)** or the [GitHub Releases](https://github.com/ShendonC/runacast-installer/releases) tab.
2. *(Optional)* Verify SHA-256 against `SHA256SUMS.txt` attached to the release:
   ```powershell
   Get-FileHash .\RunaCast-Instalador.exe -Algorithm SHA256
   ```
3. Run `RunaCast-Instalador.exe` (no Administrator / UAC prompt required) to install or update RunaCast across your Discord / Vesktop client cleanly.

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
cargo test --manifest-path .\runacast-audio\Cargo.toml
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
