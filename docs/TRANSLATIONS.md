# Translating Svichka

The desktop ships separate UTF-8 catalogs for [Russian](../desktop/src/renderer/src/locales/ru.json), [English](../desktop/src/renderer/src/locales/en.json) and [Simplified Chinese](../desktop/src/renderer/src/locales/zh.json). The renderer, Windows tray, native dialogs and desktop transport messages share these files. The Windows worker embeds the same catalogs for the classic WinForms interface (the `legacy` section).

## Improving an existing language

1. Fork `korsun009/app-svichka` and create a topic branch.
2. Open the JSON file for the language. Keep its structure aligned with `ru.json`. Edit the string values and preserve all named placeholders, including `{{version}}`, `{{count}}` and `{{appName}}`. Their order can change. The classic interface also uses .NET numbered placeholders such as `{0}`.
3. Preserve the spelling of product and publisher names, paths, command flags, file names and API routes. Keep button and tab labels short enough for the 730 × 480 window.
4. Run the checks below. Open a pull request stating the locale and what changed. Attach a screenshot if a translated label changes the layout.

## Adding a language

Copy `ru.json` to a new file named with the language code and translate all values. Register the catalog and its formatting locale in [i18n.ts](../desktop/src/renderer/src/locales/i18n.ts), update the system-language mapping for startup messages, and add its native display name and option to the [language selector](../desktop/src/renderer/src/SettingsPage.tsx).

Extend the language union in [desktop contracts](../desktop/src/shared/contracts.ts). Update language normalization and storage in [Localization.cs](../codex-account-switcher/Core/Localization.cs), the desktop bridge, the API language setting and reset announcement translations. Register the embedded locale in the .NET localizer and add it to the native language list. Test that selecting the new language survives restarting the application.

## Windows installers

The EXE and MSI share the welcome, upgrade and shortcut text in `installer`. The MSI also reads the native wizard labels under `installer.msi`. Windows Installer sets the session language from the Windows user locale. Keep MSI fields such as `[LogonUser]` intact. A single ampersand marks a keyboard shortcut on a button. Static captions should use ordinary text.

The native MSI build uses Visual Studio 2022 C++ Build Tools and a Windows SDK to compile the matching x86 or x64 directory action. For an upgrade, verify the first screen, folder selection and confirmation with an earlier fixture installed in a custom path. Switch between the current-user and all-users scopes and back before confirming.

## Checking translations

From the repository root on Windows:

```powershell
pnpm --dir desktop install --frozen-lockfile
pnpm --dir desktop typecheck
pnpm --dir desktop exec vitest run tests/renderer/i18n.test.ts
pwsh -NoProfile -File .\scripts\test-local.ps1
```

The catalog tests check the full key tree and placeholders across languages. Include the new locale in those checks. Open Settings in the real application and check the language selector, menus, dialogs and version stamp in both themes.
