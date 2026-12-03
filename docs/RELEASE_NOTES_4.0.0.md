# Svichka 4.0.0

## Русский

- В шапке каждого раздела теперь есть его название, действия, вкладки и печать с версией. Окно получило собственные кнопки управления. Окно можно закрыть в трей и открыть снова, в том числе повторным запуском EXE. Язык, тему и часовой пояс можно выбрать в новых выпадающих списках с клавиатуры.
- На карточке профиля виден тариф, когда Codex его сообщает. Зелёная полоска означает остаток от 40%, жёлтая — от 10%, красная — меньше 10%. При нуле у карточки появляется красный контур. Лимиты и выданные дополнительные сбросы проверяет один воркер.
- Во вкладке «Сбросы» видно, что объявили, откуда взята информация и на каких профилях уже появились изменения. У даты без времени нет ложной точности. Когда объявление переведено в историю, его можно убрать вручную, даже если на части профилей ещё нет подтверждения. Снимок в истории фиксируется.
- При переключении Свичка сохраняет поддерживаемые локальные черновики Codex. Итог появляется в уведомлении о переходе. Файлы, на которые ссылаются вложения, должны оставаться доступны.
- На странице API выбери порт, включи сервис и выдай ключ для нужных групп. Если ПК за NAT, он может сам подключаться к твоему Linux-серверу. Сервер хранит очередь действий отдельно для каждого устройства. Старые подключения нужно создать заново.
- В нижнем правом углу Windows появились отдельные уведомления об обновлении, переходе и новом сбросе. Их можно отключать по типу. При откладывании обновления напоминания приходят через сутки, двое, трое и далее. Перед обновлением можно открыть полную заметку о выпуске.
- Мастера EXE и MSI получили фирменное оформление. При первом запуске приложение знакомит тебя со Свичкой, после обновления показывает изменения. При установке можно выбрать каталог, область установки и ярлыки. Языковые файлы открыты для переводов сообщества.

## English

- Each section has its own actions, tabs and version stamp. You can close the window to the tray and reopen it by launching the EXE again. The window has custom controls and keyboard-accessible selectors for language, theme and time zone.
- Profile cards show the reported plan and remaining quota. Green starts at 40%, yellow at 10%; below 10% the bar is red. At zero the card gets a red outline. The quota worker also checks available banked resets.
- Reset announcements include sources, confidence, a countdown and observations for individual profiles. You can manually archive an announcement once the feed marks it historical. Archived snapshots stay fixed.
- Switching preserves supported local Codex drafts. The switch notification reports recovery. Referenced attachment files need to remain available.
- Enable the local API, choose a port and issue keys scoped to selected groups. PCs behind NAT can connect out to the Linux companion. It keeps a separate device queue and synchronizes permitted data on reconnect. Pair legacy connections again.
- Choose which desktop notices you want for updates, switches and resets. Release notes are available before installation. Snoozing an update extends the next reminder from one day to two, three and so on.
- The EXE and MSI installers have new artwork. The app shows a welcome on first launch and the changes after upgrade. Choose the installation folder, installation scope and shortcuts in setup. Community translations use JSON files.

## 中文

- 每个页面都有标题、相关操作、标签页和版本印章。关闭窗口到托盘后，可以再次运行 EXE 打开窗口。窗口支持自定义控制按钮，语言、主题和时区选择器支持键盘操作。
- 配置卡会显示可用的订阅信息。剩余量达到 40% 时为绿色，10% 至不足 40% 时为黄色，低于 10% 时为红色，归零时显示红色边框。限额工作进程也会检查额外重置权益。
- 重置公告显示来源、可信度、预计时间和各个账号的实际状态。数据源将公告标记为历史后，你可以手动归档；归档记录会保留当时的状态。
- 切换时会保留受支持的 Codex 本地草稿，并在通知中显示结果。附件所引用的原始文件仍需可访问。
- 在 API 页面启用服务并选择端口，可按功能组签发密钥。位于 NAT 后的电脑可主动连接到 Linux 服务端。服务端为各设备分别保存操作队列，重新连接时会同步获准的数据。旧连接需要重新配对。
- 可以分别设置更新、账号切换和重置的桌面通知。更新前可查看发行说明，每次推迟提醒后等待时间增加一天。
- EXE 和 MSI 安装向导采用新版设计。首次启动时介绍应用，升级后显示变更。安装时可选择文件夹、安装范围和快捷方式。社区可以通过 JSON 文件提交翻译。
