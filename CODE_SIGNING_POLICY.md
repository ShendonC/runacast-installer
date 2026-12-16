# Code Signing Policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

## Scope of Signed Artifacts

Only binaries built directly from source code in this public MIT-licensed repository on GitHub-hosted runners (`windows-latest`) are eligible for signing:

1. **`RunaCast-Instalador.exe`** — compiled from [`installer-win/`](installer-win/) using the Windows `.NET Framework 4.x` C# compiler (`csc.exe`) with the embedded [`app.manifest`](installer-win/app.manifest) (`asInvoker`).
2. **`runacast-audio.exe`** — compiled from [`runacast-audio/`](runacast-audio/) using the official Rust toolchain (`cargo build --release --locked`).

No closed-source, third-party, or precompiled executables are signed under this policy.

## Team Roles & Approval Process

| Role | GitHub Account(s) | Responsibilities |
|---|---|---|
| **Committers / Authors** | [`@ShendonC`](https://github.com/ShendonC) | Maintain source code, update manifests, and tag releases. |
| **Reviewers** | [`@ShendonC`](https://github.com/ShendonC), [`@BrunoYDev`](https://github.com/BrunoYDev) | Review pull requests and verify build provenance before release. |
| **Approvers** | [`@ShendonC`](https://github.com/ShendonC) | Manually verify GitHub Actions build logs/checksums and approve signing requests in SignPath (2FA enforced). |

## Build Provenance

- All release builds run exclusively on GitHub-hosted `windows-latest` runners via [`.github/workflows/build-and-sign.yml`](.github/workflows/build-and-sign.yml).
- Unsigned artifacts are uploaded via native GitHub workflow artifacts and submitted directly to SignPath via `signpath/github-action-submit-signing-request`.
- Release signing requires manual approval in SignPath before signed executables are published to GitHub Releases.

## Privacy Policy

- **`RunaCast-Instalador.exe`** does **not** collect, store, or transmit personal data, analytics, or telemetry. It connects exclusively over HTTPS to `https://runacast.pages.dev` to fetch the latest release manifest and verified plugin bundle (with SHA-256 verification) for local installation into the user's Discord/Vesktop client.
- **`runacast-audio.exe`** operates **100% offline** with zero network connections. It uses standard Windows WASAPI process-loopback APIs to stream stereo PCM audio from a user-selected application process to `stdout` for local WebRTC screen sharing.

## Verifying Signed Binaries

On Windows PowerShell:

```powershell
Get-AuthenticodeSignature .\RunaCast-Instalador.exe | Format-List
Get-AuthenticodeSignature .\runacast-audio.exe | Format-List
```

Both commands should report `Status : Valid` and a certificate issued to **SignPath Foundation**.
