# GraffitiLog 开发笔记

> 玩家向的说明见仓库根目录的 `README.md`。

`gogh Focus with Your Avatar` 的 MelonLoader Mod：记录谁进入了 / 离开了共享画布（涂鸦），在涂鸦场景左下角显示「画布使用记录」按钮，点开可看头像、名字和 IN/OUT 时间。

- 当前版本：**1.0.14**（适配 2026-12-21 更新后的游戏 / MelonLoader 0.7.x）
- 作者：XingMang
- 依赖：MelonLoader（net6），无其他依赖

## 功能

- 进入画布记 IN，离开画布记 OUT
- 退出整个房间 / 退出游戏 / 启动时自动清空记录（只离开画布回房间不清空）
- 默认静音（不输出 mod 日志）

## 安装

1. 给游戏安装 MelonLoader
2. 把 `GraffitiLog.dll` 放进 `游戏目录\Mods\`（或从 Releases 下载 `GraffitiLog.dll`）
3. 重启游戏

## 构建

```bash
dotnet build GraffitiLog.csproj -c Release -p:GameDir="<gogh 安装目录>"
```

`GameDir` 解析顺序：`-p:GameDir=...` > 环境变量 `GOGH_GAME_DIR` > 默认 Steam 路径；需要本机装过游戏 + MelonLoader（提供引用程序集）。

## 文件

`GraffitiLogMod.cs` · `GraffitiLog.csproj`