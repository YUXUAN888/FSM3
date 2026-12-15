# FSM3.10

面向 Windows x64 的 Minecraft Java 版启动器，由 Yu_Xuan 开发。使用 .NET 10 和 WPF，提供浅色与深色界面，支持调整动效或跟随系统。

[使用与构建说明](docs/FSM3.10.md) · [深色首页](docs/FSM3.10-night.png) · [资源搜索](docs/FSM3.10-resources.png) · [历史版本 Beta42](https://github.com/YUXUAN888/FSM3/tree/Beta42)

![FSM3.10 浅色首页](docs/FSM3.10-day.png)

## 功能

- 管理多个游戏文件夹，分别配置 Java、内存、启动参数和版本隔离。
- 安装原版、Fabric、Quilt、Forge 和 NeoForge，校验游戏文件，按需下载 Java。
- 使用 Microsoft 账号、离线角色或外置账号登录，查看启动日志和异常退出提示。
- 从 Modrinth 和 CurseForge 获取资源，检查前置依赖，批量导入、启用和禁用本地模组。
- 导入整合包，导出 `.mrpack`，备份世界并以新名称恢复。

## 快速构建

在 Windows 上安装 .NET 10 SDK 和 PowerShell 7，进入仓库根目录执行以下命令。

```powershell
./scripts/Test.ps1
./scripts/Publish.ps1
```

输出为 `artifacts/FSM3.10.exe`。默认构建不含个人 CurseForge 密钥。游戏本体与 Java 按需下载。运行自包含版启动器无需另装 .NET。

## 项目结构

| 路径 | 内容 |
| --- | --- |
| `src/FSM3.App` | WPF 应用入口、窗口、页面、控件、系统服务和图片 |
| `src/FSM3.Core` | 账号、资源管理、下载、安装、启动和存储 |
| `tests/FSM3.Tests` | 离线回归、在线安装和游戏演示测试 |
| `tests/FSM3.VisualTests` | 交互、主题、动画、布局和权限测试 |
| `tests/FSM3.PublishedTests` | 单文件 EXE 启动、运行库、保存与退出测试 |
| `scripts` | 测试和发布脚本 |
| `docs` | 使用说明、构建说明和界面预览 |

解决方案入口是 `FSM3.sln`。版本号、产品名和通用编译设置位于 `Directory.Build.props`。调试时请选择 `FSM3.App` 作为启动项目。

## 许可与服务

源代码使用 [GNU GPL v3](LICENSE)。感谢 bangbang93 提供 [BMCLAPI](https://bmclapi2.bangbang93.com/) 下载镜像，以及 [Modrinth](https://modrinth.com/) 和 [CurseForge](https://www.curseforge.com/) 提供资源服务。游戏和第三方资源的权利归各自权利人。FSM3 是独立开发的启动器，与 Mojang 和 Microsoft 无隶属关系。
