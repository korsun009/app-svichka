# Svichka for Windows

<img src="../../desktop/src/renderer/src/assets/svichka-graphite.svg" alt="" width="80" height="80">

[Main README](../../README.md) | [Русский](../ru/README.md) | [中文](../zh/README.md)

Svichka is an open-source Windows app for switching multiple OpenAI Codex accounts, viewing 5-hour and weekly limits, and optionally controlling Codex through Telegram. Saved profiles share the local project and chat sidebar on this computer.

Developed by **`korsyn.<div>`** under the [MIT license](../../LICENSE). [korsyn.net](https://korsyn.net/)

## Download 3.1.2

Get the release from [GitHub Releases](https://github.com/korsun009/app-svichka/releases/latest) and verify `SHA256SUMS.txt`.

| Windows | Universal EXE installer | Architecture installer | MSI | Portable |
| --- | --- | --- | --- | --- |
| 10/11 x64 | `Svichka-3.1.2-Setup.exe` | `Svichka-3.1.2-x64-Setup.exe` | `Svichka-3.1.2-x64-Setup.msi` | `Svichka-3.1.2-x64-Portable.zip` |
| 10 x86 | `Svichka-3.1.2-Setup.exe` | `Svichka-3.1.2-ia32-Setup.exe` | `Svichka-3.1.2-ia32-Setup.msi` | `Svichka-3.1.2-ia32-Portable.zip` |

`ia32` means 32-bit x86 Windows. Builds are self-contained. macOS, Linux, Windows 8, and Windows 8.1 are unsupported.

> To upgrade, close the app and run the matching Svichka installer in the same scope. For portable use, unpack the new ZIP into a separate folder and open `Svichka.exe`.

## Highlights

- GUI profile creation, removal, and switching.
- DPAPI CurrentUser encryption for saved sign-ins and backups.
- `auth.json` validation, backup, and rollback.
- 5-hour and weekly Codex usage limits without token output.
- Background monitoring from the Windows tray and exportable diagnostic logs.
- Russian, English, and Chinese UI plus four themes.
- Optional authenticated Remote API and button-first Telegram bot.

## Use

Install the recommended NSIS EXE, MSI, or portable ZIP. Add an account in the guided flow, open Codex, sign in manually, then return and save that sign-in. Use **Switch** on profile cards. Avoid normal Codex logout between saved profiles because it can revoke refresh tokens.

For upgrades from 2.3.1 or 2.3.2, follow the [3.1 upgrade instructions](../UPDATES_3.1.md) to identify the existing installation type. The first launch migrates profile names and settings and keeps the same Codex Home.

## Security

Switching a saved sign-in carries local projects, chat assignments, pins and sections into the destination sidebar. Cloud items stay with their account. Saved sign-ins are encrypted as `auth.dpapi` with Windows DPAPI for the current Windows user. They are intentionally not portable to another PC or Windows user. A synchronized profile name can appear elsewhere, but its encrypted credentials cannot be decrypted there and must be recorded again.

Tokens are not stored in SQLite, printed in the UI, or returned by the Remote API. The app does not bypass OpenAI limits, subscriptions, or access controls.

## Telegram and translations

See the [GUI and Telegram setup guide](../TELEGRAM_GUI_SETUP.md), [Remote API](../REMOTE_API.md), and the separate [bot-codex-remote](https://github.com/korsun009/bot-codex-remote) deployment repository.

Community translations are welcome through a fork and pull request. Edit [`desktop/src/renderer/src/locales/translations.json`](../../desktop/src/renderer/src/locales/translations.json), preserve the key tree and `{{placeholders}}`, validate, and open a PR. See [TRANSLATIONS.md](../TRANSLATIONS.md).

Build and contribution details are in the [main README](../../README.md), [CONTRIBUTING.md](../../CONTRIBUTING.md), and [v3.1.2 release notes](../RELEASE_NOTES_3.1.2.md).

## Encrypted profile transfer

In Settings, choose **Export profiles**, select saved accounts, then enter and confirm a password. Move the `.codexprofiles` file to the other computer and choose **Import profiles** there. Imports add profiles without replacing existing accounts or changing the current Codex login. Keep the password separately; it cannot be recovered. Chats, projects and remote-control settings are not included.

## Encrypted profile transfer

Export selected saved accounts from Settings into a password-protected `.codexprofiles` file, then import it on another computer. Existing profiles and the current login remain intact. Keep the password separately; it cannot be recovered. Chats, projects and remote-control settings are not included.
