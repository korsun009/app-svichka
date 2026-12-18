# Svichka for Windows

<img src="desktop/src/renderer/src/assets/svichka-graphite.svg" alt="" width="80" height="80">

[![Latest release](https://img.shields.io/github/v/release/korsun009/app-svichka?display_name=tag)](https://github.com/korsun009/app-svichka/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/korsun009/app-svichka/total)](https://github.com/korsun009/app-svichka/releases)
[![Windows 10/11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)](https://github.com/korsun009/app-svichka/releases/latest)
[![License: MIT](https://img.shields.io/github/license/korsun009/app-svichka)](LICENSE)

[Русский](docs/ru/README.md) | **English** | [中文](docs/zh/README.md)

Svichka is an open-source Windows desktop app for safely switching between multiple OpenAI Codex accounts, viewing 5-hour, weekly, and monthly usage limits, and connecting authorized API clients. It keeps one shared Codex Home for chats, projects, MCP servers, plugins, skills, and settings and carries the local sidebar layout when switching saved sign-ins.

Developed by **`korsyn.<div>`**. [korsyn.net](https://korsyn.net/)

Svichka 4.2.0 is in development on this branch. [Changes in 4.2.0](docs/RELEASE_NOTES_4.2.0.md).

## 4.2.0 Windows packages

Download assets from [GitHub Releases](https://github.com/korsun009/app-svichka/releases/latest) and verify them with `SHA256SUMS.txt`.

| Windows | Universal EXE installer | Architecture installer | MSI | Portable |
| --- | --- | --- | --- | --- |
| 10/11 x64 | `Svichka-4.2.0-Setup.exe` | `Svichka-4.2.0-x64-Setup.exe` | `Svichka-4.2.0-x64-Setup.msi` | `Svichka-4.2.0-x64-Portable.zip` |
| 10 x86 | `Svichka-4.2.0-Setup.exe` | `Svichka-4.2.0-ia32-Setup.exe` | `Svichka-4.2.0-ia32-Setup.msi` | `Svichka-4.2.0-ia32-Portable.zip` |

`ia32` is the Electron name for 32-bit x86 Windows. The self-contained builds do not require a separate .NET installation. macOS, Linux, Windows 8, and Windows 8.1 are not supported.

> To upgrade an existing EXE or MSI installation, close the app and run the matching Svichka installer in the same scope. For portable use, unpack the new ZIP into a separate folder and open Svichka.exe. Your profiles are shared with the previous version.

## Features

- Set quota thresholds and a profile order in **Settings → Automations**. Returning after a reset and sending a greeting to start a new period are independent options.
- Choose other computers when switching. Connect directly over HTTPS on a reachable network or use the Linux companion.
- Use **Codex tools** for web search, image generation and editing, and audio transcription. Connect [Paseo](paseo/README.md) or [Pi](pi/README.md) from the same page.
- Add, rename, remove, and switch Codex account profiles from a Russian, English, or Chinese interface.
- Keep chats, projects, sessions, MCP servers, plugins, skills, and tool configuration shared in one `.codex` directory.
- Encrypt saved profile credentials with Windows DPAPI for the current Windows user.
- Validate `auth.json`, create an encrypted backup, and support rollback before replacing the live sign-in.
- Show 5-hour, weekly, and monthly Codex limits for all saved profiles without displaying bearer tokens.
- Find and start Codex desktop processes from installed and packaged Windows locations.
- Store app settings and profile metadata in a local SQLite database.
- Keep limits and Codex monitoring active from the Windows tray, and export diagnostics from the backups and logs page.
- Provide scoped local API keys and a self-hosted companion for PCs behind NAT.
- Support automatic, dark, gray, and light themes.

## Quick Start

1. Install the recommended NSIS `.exe`, install the MSI, or unpack the portable ZIP.
2. Open **Svichka** and confirm the detected Codex Home folder.
3. Select **Add account**, enter a display name, and open Codex from the guided flow.
4. Sign in to the required account in Codex, return to the switcher, and save the sign-in.
5. Use **Switch** on a profile card. Do not use the normal Codex logout button between saved profiles because logout can revoke the refresh token.

Svichka 4.1 selects an update that matches your installation format and architecture. If an older updater refuses the first upgrade, download the matching 4.1 installer or portable ZIP from GitHub Releases once the release is available.

## Security Model

- Switching a saved profile also merges local projects, chat assignments, pins and sections into its Codex sidebar. Codex keeps its shared chat database and files in place. Cloud projects and cloud chats belong to the signed-in account. Svichka restores supported drafts for local chats, including references to attachments that are still on disk.
- Saved profile credentials and credential backups are encrypted as `auth.dpapi` with Windows DPAPI `CurrentUser`.
- A legacy plaintext profile is migrated only after encrypted write, decrypt, validation, and byte comparison succeed; the legacy file is then deleted.
- DPAPI files are bound to the Windows user profile. Do not sync or copy them to another PC as a credential-transfer mechanism. Profile names may appear on another synchronized PC, but encrypted sign-ins are not portable.
- Codex sign-ins stay outside the API. Local API keys are stored as hashes, and companion device keys are encrypted with Windows DPAPI.
- The app does not bypass subscriptions, rate limits, account controls, or OpenAI access rules.

See [SECURITY.md](SECURITY.md) for reporting and deployment boundaries.

## API and outbound connections

Create scoped local keys and manage the loopback port on the API page. For PCs behind NAT, run the matching Linux companion in Docker and pair each PC through an outbound HTTPS connection. [Setup, routes and client authorization](docs/LOCAL_API.md).

## Updates

Svichka is the new name for Codex Account Switcher. The first upgrade to Svichka is manual. Use the same architecture and installer type to replace your current installation. The existing [3.1 upgrade instructions](docs/UPDATES_3.1.md) explain how to identify earlier installation types and where the shared data is stored.

## Community Translations

Community translations are welcome. Fork the repository, edit the language entries in [`desktop/src/renderer/src/locales`](desktop/src/renderer/src/locales), keep the key structure and `{{placeholders}}` aligned with Russian, run the validation commands, and open a pull request. The complete workflow is in [docs/TRANSLATIONS.md](docs/TRANSLATIONS.md).

## Build and Test

Use Windows 10/11, PowerShell 7.4+, .NET 8 SDK, Python 3.11+ and Node.js 22.12+ with the pnpm version pinned in `desktop/package.json`. MSI packaging also uses the Visual Studio C++ Build Tools and Windows SDK for x64 and x86.

```powershell
pnpm --dir desktop install --frozen-lockfile
pwsh -NoProfile -File .\scripts\test-local.ps1
```

To build release packages, run `pwsh -NoProfile -File .\scripts\build-release.ps1`. The build runs the full local test suite.

The production build rejects unsigned executables by default. `-AllowUnsigned` is reserved for explicit local candidates and does not make them signed.

See [CONTRIBUTING.md](CONTRIBUTING.md) and the [4.2.0 release notes](docs/RELEASE_NOTES_4.2.0.md).

## License

The [MIT license](LICENSE) allows commercial use, modification, and redistribution. Keep the copyright and license notices with copies or substantial portions of the software.

## Encrypted profile transfer

In Settings, choose **Export profiles**, select saved accounts, then enter and confirm a password. Move the `.codexprofiles` file to the other computer and choose **Import profiles** there. Imports add profiles without replacing existing accounts or changing the current Codex login. Keep the password separately; it cannot be recovered. Chats, projects and remote-control settings are not included.
