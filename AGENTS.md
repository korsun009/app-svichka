# Локальные тесты Svichka

Перед каждой сборкой выполняй полный локальный прогон. Штатные команды сборки и упаковки запускают его автоматически. Падение, пропуск или отсутствие обнаруженных тестов в обязательном наборе останавливает упаковку.

Из корня репозитория запускай `pwsh -NoProfile -File .\scripts\test-local.ps1`. Нужны Windows, PowerShell 7.4+, .NET SDK 8, Node.js 22.12+ и зафиксированная версия pnpm. Для первой установки зависимостей выполни `pnpm --dir desktop install --frozen-lockfile`. Playwright использует Electron проекта.

Если в рабочей копии уже используется junction `desktop/node_modules` к установленным зависимостям и pnpm останавливается с `ERR_PNPM_UNSAFE_MODULES_DIR`, выполни `$env:pnpm_config_verify_deps_before_run = 'warn'` в текущем сеансе PowerShell перед запуском тестов. Для чистой сборки скрипт сам устанавливает зависимости из lockfile в отдельный каталог.

| Проверки | Где лежат | Как запустить отдельно |
| --- | --- | --- |
| .NET unit, интеграционные и регрессионные | `codex-account-switcher/CodexAccountSwitcher.Tests/` | Из корня `dotnet test .\codex-account-switcher\CodexAccountSwitcher.Tests\CodexAccountSwitcher.Tests.csproj -c Release` |
| Electron unit и регрессионные | `desktop/tests/main/`, `desktop/tests/renderer/` | Из `desktop` — `pnpm test` |
| TypeScript | `desktop/tsconfig.json` | Из `desktop` — `pnpm typecheck` |
| Обязательные E2E | `desktop/tests/e2e/*.local.spec.ts`, `desktop/playwright.local.config.ts` | Из `desktop` — `pnpm exec electron-vite build`, затем `pnpm test:e2e` |
| Дополнительные проверки установщиков, архивов, обновлений и внешнего вида | `scripts/test-*-app.ps1`, `scripts/test-updater-feed.ps1`, `scripts/test-upgrade-matrix.ps1`, `desktop/tests/e2e/` | По параметрам соответствующего скрипта или через `pnpm exec playwright test --config playwright.config.ts` с предусмотренными тестовыми переменными |
| Проверка перехода с 2.3.1 и 2.3.2 на 3.1 | `scripts/test-v2-migration.ps1` | Запустить на упакованных x64 и x86 бэкендах по [инструкции обновления](docs/UPDATES_3.1.md). Для Svichka указать `-CandidateVersion 3.2.0` |

Сборочные входы `pnpm build`, `pnpm package:dir`, `pnpm package:win` из `desktop` и `scripts/build-release.ps1` используют один обязательный прогон. Компиляция Electron внутри прогона готовит приложение для E2E. После успешного E2E сборщик берёт этот же бандл в упаковку.

Отчёты xUnit и Vitest сохраняются локально в `desktop/test-results/unit-*/`. Обязательный E2E сохраняет следы сбоев в `desktop/test-results/e2e/`. Дополнительный прогон Playwright использует `desktop/test-results/manual-e2e/` для своих трассировок.

Для каждой новой функции добавляй юнит-тесты её поведения. При изменении существующей функции обновляй её тесты. Проверяй рабочий сценарий, ошибки и важные крайние случаи. Для любого воспроизводимого сбоя добавляй регрессионный тест, который падает без исправления. Поддерживай существующие регрессии при изменениях форматов, таймеров и процессов.

Обязательные E2E покрывают часто используемые сценарии через кнопки и формы приложения. Для новой основной функции добавляй или обновляй `*.local.spec.ts` и проверяй, что общий прогон выполняет сценарий. Запускай тесты на временных каталогах и синтетических профилях. Для сценариев с Codex подменяй его запуск тестовым процессом. Рабочие профили, история, учётные данные и приложение пользователя остаются вне тестов.
