# GraffitiLog（画布使用记录）

> 谁进了涂鸦画布、谁离开了，一目了然。

[![Latest Release](https://img.shields.io/github/v/release/xing45/GraffitiLog?display_name=tag&style=flat-square)](https://github.com/xing45/GraffitiLog/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/xing45/GraffitiLog/total?style=flat-square)](https://github.com/xing45/GraffitiLog/releases)

**[下载 GraffitiLog.dll](https://github.com/xing45/GraffitiLog/releases/latest/download/GraffitiLog.dll)　·　[查看下载页](https://github.com/xing45/GraffitiLog/releases/latest)**

![画布使用记录](docs/preview.jpg)

上图：多人房间的涂鸦场景里，左下角多了「画布使用记录」按钮（红框）；点开就是记录面板（头像、名字、IN / OUT 时间）。

## 这是什么？

GraffitiLog 是一个 gogh 的小模组：记录谁**进入**了 / **离开**了共享画布（涂鸦），并在涂鸦场景左下角显示「画布使用记录」按钮。

安装很简单：装好 MelonLoader，把 `GraffitiLog.dll` 丢进 `Mods`，再开启游戏。没有别的依赖，不用配置。

## 功能

- 有人进画布 → 记一条 `IN`；离开画布 → 记一条 `OUT`。
- 每条记录显示头像、名字、IN / OUT 时间。
- 退出整个房间 / 退出游戏 / 启动游戏时自动清空记录（只离开画布回房间不会清空）。
- 有记录时左下角才出现「画布使用记录」按钮，点开看，点「关闭」收起。

## 入口

![入口](docs/preview.jpg)

（同上图）就是涂鸦场景左下角这个「画布使用记录」按钮。

## 安装方式

### 第 1 步：安装 MelonLoader

1. 打开 [MelonLoader Installer 官方下载页](https://github.com/LavaGang/MelonLoader.Installer/releases)。
2. 下载安装器并打开，选 gogh 的 `gogh.exe`。
3. 版本选 **MelonLoader 0.7.3**，点 **Install**。

### 第 2 步：启动一次游戏

从 Steam 开启 gogh，看到游戏主画面后关掉游戏。这一步会生成 `Mods` 文件夹。

### 第 3 步：放入 DLL

1. 到 [Releases](https://github.com/xing45/GraffitiLog/releases/latest) 下载 `GraffitiLog.dll`。
2. 放进 gogh 文件夹的 `Mods`。
3. 再开游戏，完成。

```text
gogh 文件夹\Mods\GraffitiLog.dll
```

（没有其他依赖，不需要带别的文件。）

游戏文件夹位置：**Steam 收藏库 → 右键 gogh → 管理 → 浏览本机文件**。

## 下载

- [下载 GraffitiLog.dll](https://github.com/xing45/GraffitiLog/releases/latest/download/GraffitiLog.dll)
- [查看下载页](https://github.com/xing45/GraffitiLog/releases/latest)
- [MelonLoader Installer 官方下载](https://github.com/LavaGang/MelonLoader.Installer/releases)

## 确认成功

进多人房间的涂鸦（画布）场景，左下角出现「画布使用记录」按钮，点开能看到 IN / OUT 记录就是成功。

## 已知问题

- 记录只在本机显示（自己看得到，别人看不到）。
- 只记画布场景里的进出；离开画布回房间不会清空，退出整个房间 / 退游戏才清空。
- 目前是测试版，游戏官方更新后可能暂时不兼容。

## 常见问题

### 记录是空的？

要有人在涂鸦画布里进 / 出（包括你自己）才会有记录；刚进房间还没人进过画布就是空的。

### 可以和其他模组一起用吗？

可以。它只在涂鸦场景里加一个按钮和记录面板。

## 移除

关掉游戏，删掉这个文件即可：

```text
Mods\GraffitiLog.dll
```

## 作者

**XingMang**（星茫）

---

<details>
<summary>给开发者</summary>

- 构建：`dotnet build GraffitiLog.csproj -c Release -p:GameDir="<gogh 安装目录>"`
- 源码：`GraffitiLogMod.cs` · 笔记：[docs/DEVNOTES.md](docs/DEVNOTES.md)

</details>
