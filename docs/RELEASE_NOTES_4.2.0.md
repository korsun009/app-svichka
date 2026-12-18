# Svichka 4.2.0

## Русский

- В «Лимитах Codex» видно, когда Свичка в последний раз получила данные. Она повторяет опрос примерно раз в 35 секунд. При отказе авторизации сохранённого профиля Свичка пробует обновить его вход. Данные старше минуты помечаются как устаревшие.
- В автоматизации укажи пороги для пяти часов, недели и месяца и задай порядок профилей. После последнего профиля переключения останавливаются. Можно разрешить возврат после сброса. Если чат занят или данные устарели, Свичка ждёт.
- Отдельно можно включить запуск нового периода. Если после сброса до 100% срок продолжает сдвигаться 15 минут, Свичка один раз отправляет «Привет» через Codex и проверяет следующие показания. Запрос расходует лимит и не попадает в рабочий чат.
- В разделе API подключи другие ПК напрямую по HTTPS или через Linux-компаньон 4.2.0. Отметь нужные компьютеры при переключении. На каждом должен быть готов один профиль с таким же названием.
- В «Инструментах» выбери профиль для поиска, генерации и редактирования картинок или расшифровки аудио. Настройки инструментов профиля переносятся вместе с ним. Выбранная модель изображения запрашивается без автоматической замены. Доступ определяет сервис.
- Плагин Paseo и расширение Pi входят в сборку. В Paseo кнопка открывает панель текущего чата. Полное окно можно вызвать на ПК со Свичкой. В Pi команда `/svichka` меняет профиль между ходами. Если Codex CLI использует общий вход, изолированное переключение чата недоступно.

## English

- Usage refresh runs about every 35 seconds. Svichka retries an expired saved sign-in and flags readings older than a minute.
- Set an ordered list and independent five-hour, weekly and monthly thresholds. Switching waits for fresh readings and idle chats, then stops at the last profile. Returning after a reset is optional.
- A separate option sends one “Привет” request if a full weekly or monthly window keeps sliding for 15 minutes after a reset. It consumes quota and checks subsequent readings without posting to a working chat.
- Link reachable PCs over HTTPS or use Linux companion 4.2.0. Select targets on each switch. Each PC needs one ready profile with the matching display name.
- Use Codex tools for search, image generation, edits and transcription. Profile exports include tool preferences. The provider determines model access. Failed requests do not fall back to another image model.
- The Paseo plugin and Pi extension ship with the app. Open the chat panel in Paseo or request the full window on the host. Pi supports switching between turns with `/svichka`. A shared Codex CLI login cannot be changed for one chat in isolation.

## 中文

- 大约每 35 秒刷新一次额度。保存的登录过期时会尝试续期，并标记超过一分钟的数据。
- 可设置五小时、每周和每月阈值及账号顺序。自动切换会等待新数据和空闲对话，到最后一个账号后停止。可选择在额度重置后返回。
- 可单独启用新周期启动功能。每周或每月额度恢复到 100% 后，如果重置时间持续移动 15 分钟，会发送一次“Привет”并检查后续读数。此操作消耗额度，不会在工作对话中发言。
- 通过 HTTPS 直连可达的电脑，或使用 Linux 配套服务 4.2.0。每次切换时选择目标电脑。每台电脑上需有唯一同名且可用的账号。
- Codex 工具支持搜索、生成和编辑图片及音频转录。导出账号时会保留工具偏好。模型权限取决于服务，失败时不会自动更换图片模型。
- 随应用提供 Paseo 插件和 Pi 扩展。可在 Paseo 打开对话面板或在主机上打开完整窗口。在 Pi 中可通过 `/svichka` 在两轮对话之间切换账号。共享登录的 Codex CLI 无法仅为单个对话切换账号。
