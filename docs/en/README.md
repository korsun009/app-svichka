# Svichka for Windows

<img src="../../desktop/src/renderer/src/assets/svichka-graphite.svg" alt="" width="80" height="80">

[Main README](../../README.md) | [Русский](../ru/README.md) | [中文](../zh/README.md)

Svichka is an open-source Windows app for switching multiple OpenAI Codex accounts, viewing 5-hour, weekly, and monthly limits, and connecting scoped API clients. Saved profiles share the local project and chat sidebar on this computer.

Developed by **`korsyn.<div>`** under the [MIT license](../../LICENSE). [korsyn.net](https://korsyn.net/)

[Download Svichka 4.2.0](https://github.com/korsun009/app-svichka/releases/tag/v4.2.0) · [What's new](../RELEASE_NOTES_4.2.0.md)

## 4.2.0 Windows packages

Get the release from [GitHub Releases](https://github.com/korsun009/app-svichka/releases/latest) and verify `SHA256SUMS.txt`.

| Windows | Universal EXE installer | Architecture installer | MSI | Portable |
| --- | --- | --- | --- | --- |
| 10/11 x64 | `Svichka-4.2.0-Setup.exe` | `Svichka-4.2.0-x64-Setup.exe` | `Svichka-4.2.0-x64-Setup.msi` | `Svichka-4.2.0-x64-Portable.zip` |
| 10 x86 | `Svichka-4.2.0-Setup.exe` | `Svichka-4.2.0-ia32-Setup.exe` | `Svichka-4.2.0-ia32-Setup.msi` | `Svichka-4.2.0-ia32-Portable.zip` |

`ia32` means 32-bit x86 Windows. Builds are self-contained. macOS, Linux, Windows 8, and Windows 8.1 are unsupported.

> From 4.1.0, select **Update** in Svichka. The updater chooses the matching format and architecture and verifies the signed manifest and package checksum. From 4.0 or earlier, [upgrade manually](../UPDATES_3.1.md) using the same installer type, architecture and scope. For portable use, unpack the ZIP into a separate folder and open `Svichka.exe`.

## Highlights

- Set quota thresholds and a profile order in **Settings → Automations**. Returning after a reset and sending a greeting to start a new period are independent options.
- Choose other computers when switching. Connect directly over HTTPS on a reachable network or use the Linux companion.
- Use **Codex tools** for web search, image generation, edits and transcription. Connect [Paseo](../../paseo/README.md) or [Pi](../../pi/README.md) from the same page.
- GUI profile creation, removal, and switching.
- DPAPI CurrentUser encryption for saved sign-ins and backups.
- `auth.json` validation, backup, and rollback.
- 5-hour, weekly, and monthly Codex usage limits without token output.
- Background monitoring from the Windows tray and exportable diagnostic logs.
- Russian, English, and Chinese UI plus four themes.
- Scoped PC API and outbound connections to a self-hosted Linux companion.

## Use

Install the recommended NSIS EXE, MSI, or portable ZIP. Add an account in the guided flow, open Codex, sign in manually, then return and save that sign-in. Use **Switch** on profile cards. Avoid normal Codex logout between saved profiles because it can revoke refresh tokens.

For upgrades from 2.3.1 or 2.3.2, follow the [3.1 upgrade instructions](../UPDATES_3.1.md) to identify the existing installation type. The first launch migrates profile names and settings and keeps the same Codex Home.

## Security

Switching a saved sign-in carries local projects, chat assignments, pins and sections into the destination sidebar. Cloud items stay with their account. Saved sign-ins are encrypted as `auth.dpapi` with Windows DPAPI for the current Windows user. They are intentionally not portable to another PC or Windows user. A synchronized profile name can appear elsewhere, but its encrypted credentials cannot be decrypted there directly. Use the password-protected export to transfer them.

Codex sign-ins stay outside the API. SQLite stores only a hash for each local API key and a Windows DPAPI-encrypted credential for each companion connection. The app does not bypass OpenAI limits, subscriptions, or access controls.

## API and translations

See [API and Linux companion setup](../LOCAL_API.md).

Community translations are welcome through a fork and pull request. Edit [`desktop/src/renderer/src/locales`](../../desktop/src/renderer/src/locales), preserve the key tree and `{{placeholders}}`, validate, and open a PR. See [TRANSLATIONS.md](../TRANSLATIONS.md).

Build and contribution details are in the [main README](../../README.md), [CONTRIBUTING.md](../../CONTRIBUTING.md), and [v4.2.0 release notes](../RELEASE_NOTES_4.2.0.md).

## Encrypted profile transfer

In Settings, choose **Export profiles**, select saved accounts, then enter and confirm a password. Move the `.codexprofiles` file to the other computer and choose **Import profiles** there. Imports add profiles without replacing existing accounts or changing the current Codex login. Keep the password separately; it cannot be recovered. Chats, projects and remote-control settings are not included.
