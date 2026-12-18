# Windows Svichka

<img src="../../desktop/src/renderer/src/assets/svichka-graphite.svg" alt="" width="80" height="80">

[Main README](../../README.md) | [Русский](../ru/README.md) | [English](../en/README.md)

Svichka 是一款开源 Windows 桌面应用，用于安全切换多个 OpenAI Codex 账号、查看 5 小时、每周和每月限额，并可通过授权 API 连接客户端。切换配置文件时会保留本地项目、聊天归属和侧边栏分组。

开发者为 **`korsyn.<div>`**。应用采用 [MIT 许可证](../../LICENSE)。 [korsyn.net](https://korsyn.net/)

[下载 Svichka 4.2.0](https://github.com/korsun009/app-svichka/releases/tag/v4.2.0) · [更新说明](../RELEASE_NOTES_4.2.0.md)

## 4.2.0 Windows 软件包

请从 [GitHub Releases](https://github.com/korsun009/app-svichka/releases/latest) 下载，并使用 `SHA256SUMS.txt` 验证文件。

| Windows | 通用 EXE 安装包 | 架构安装包 | MSI | 便携版 |
| --- | --- | --- | --- | --- |
| 10/11 x64 | `Svichka-4.2.0-Setup.exe` | `Svichka-4.2.0-x64-Setup.exe` | `Svichka-4.2.0-x64-Setup.msi` | `Svichka-4.2.0-x64-Portable.zip` |
| 10 x86 | `Svichka-4.2.0-Setup.exe` | `Svichka-4.2.0-ia32-Setup.exe` | `Svichka-4.2.0-ia32-Setup.msi` | `Svichka-4.2.0-ia32-Portable.zip` |

`ia32` 表示 32 位 x86 Windows。构建包已包含运行环境。不支持 macOS、Linux、Windows 8 和 8.1。

> 在 Svichka 4.1.0 中点击**更新**。应用会自动选择匹配的软件包，验证更新清单的签名和软件包的校验和。使用 4.0 或更早版本时，请[手动升级](../UPDATES_3.1.md)。关闭应用后，选择与原安装类型、架构和安装范围一致的软件包。便携版请解压到独立目录并打开 Svichka.exe。

## 主要功能

- 在设置中指定额度阈值和账号顺序。可分别启用额度重置后返回首选账号和发送问候以启动新周期。
- 切换时可选择其他电脑。在可达的网络中通过 HTTPS 直连，或使用 Linux 配套服务。
- 在 Codex 工具中搜索网页、生成或编辑图片、听写和转录音频，还可连接 [Paseo](../../paseo/README.md) 和 [Pi](../../pi/README.md)。
- 在图形界面中添加、删除和切换 Codex 配置文件。
- 使用 Windows DPAPI CurrentUser 加密保存的登录和备份。
- 在替换 `auth.json` 前进行验证、备份和回滚保护。
- 显示各配置文件的 5 小时、每周和每月 Codex 限额，不显示 token。
- 支持系统托盘中的后台监控和诊断日志导出。
- 俄语、英语、中文界面和四种主题。
- 可按功能组授权的本地 API 以及连接自托管 Linux 服务端的出站连接。

## 使用与安全

安装推荐的 NSIS EXE、MSI，或解压便携版。通过应用向导创建配置文件，打开 Codex 手动登录，然后返回应用保存。不要在已保存配置文件之间使用 Codex 普通 logout，因为它可能撤销 refresh token。

切换已保存的账号时，应用会合并本地项目、聊天归属和侧边栏分组。云项目和云端聊天与登录账号关联。Svichka 可以恢复受支持的本地聊天草稿，并保留对磁盘上现有附件的引用。保存的登录以 `auth.dpapi` 加密，并绑定当前 Windows 用户。它不能作为账号凭据复制到另一台电脑或另一个 Windows 用户。同步后可能看到配置文件名称，要迁移登录信息，请导出受密码保护的配置归档并在新电脑上导入。

## API 与社区翻译

参阅[本地 API 和 Linux 服务端设置](../LOCAL_API.md)。

欢迎社区翻译。Fork 本仓库，编辑 [`desktop/src/renderer/src/locales`](../../desktop/src/renderer/src/locales)，保持所有 key 和 `{{placeholders}}` 一致，运行验证，然后提交 pull request。详细说明见 [TRANSLATIONS.md](../TRANSLATIONS.md)。

构建和贡献说明见 [Main README](../../README.md)、[CONTRIBUTING.md](../../CONTRIBUTING.md) 和 [4.2.0 release notes](../RELEASE_NOTES_4.2.0.md)。

## 加密配置文件传输

在设置中导出选定账户，输入并确认密码。在另一台电脑导入 `.codexprofiles` 文件。导入不会覆盖已有账户或切换当前登录。聊天、项目和远程控制设置不包含在文件中。密码无法恢复。
