# FBECore 构建与本地依赖分发

FBECore 为稳定版 `0.111.1` 复用 `0.111.0` Runtime，同时支持测试版 `0.114.0`。它使用 JML Dispatch：根目录的 `FBECore.dll` 是入口 DLL，真正的公共 API 位于按游戏版本区分的 `FBECore.Runtime.dll`。

`0.111.0` Runtime 支持范围为 `[0.111.0, 0.112.0)`，`0.114.0` 支持范围为 `[0.114.0, 0.115.0)`。游戏版本为 `0.115.0` 或更高时，分派器会回退使用 `0.114.0` Runtime；版本空档与无法识别的版本仍会拒绝加载。

稳定版使用 RitsuLib 0.111.0 兼容包 0.6.11 编译，测试版使用 RitsuLib 0.6.16 编译。发布包要求 RitsuLib 0.6.16 或更高版本。

## 输出位置

完整的、由游戏加载的 mod 包发布到：

```text
D:\Steam\steamapps\common\Slay the Spire 2\mods\FBECore\
  FBECore.json
  FBECore.pck
  FBECore.dll
  FBECore.dispatch.json
  runtimes\<version>\FBECore.Runtime.dll
```

编译引用镜像包含 Runtime DLL 和用于读取前置版本的 manifest，发布到工作区而非游戏目录：

```text
E:\STS\STS2\Dependencies\FBECore\
  FBECore.json
  runtimes\<version>\FBECore.Runtime.dll
```

`FBECore.json` 在此仅用于描述当前 FBECore 版本；每次构建都会覆盖为最新版本。不要把 `Dependencies` 放到游戏的 `mods` 目录内，也不要把 PCK 或入口 `FBECore.dll` 复制到该目录。游戏会递归扫描 `mods`，重复 manifest 会造成重复 mod ID。

## 构建目标

- `build`：打包当前 beta 版本，更新游戏目录和对应版本的本地 Runtime 引用。
- `build 0.111.0`：仅更新稳定版 Runtime。
- `build all`：重建所有 Runtime；会清理并重建游戏包与本地 `Dependencies\FBECore\runtimes`。
- `build all --no-deploy`：在系统临时目录创建唯一的独立暂存目录，完整构建所有 Runtime、Dispatch、Bootstrap 与 PCK，不写入游戏目录或工作区依赖镜像。`--no-deploy` 可放在版本目标之前或之后。

隔离模式会绕过“游戏正在运行”检查，因为它不会发布到游戏目录；普通构建仍保留该保护。暂存目录必须位于 Godot 项目之外，避免被递归打入 PCK。

下层 mod 必须依据 `Sts2GameVersion` 引用 `Dependencies\FBECore\runtimes\<version>\FBECore.Runtime.dll`，且设置 `Private=false`。运行时依赖仍由 manifest 中的 `FBECore` mod ID 保证加载顺序。

## 共享关键词

共享关键词归 FBECore 所有。本地化表放在 `FBECore/localization/<语言>/card_keywords.json`，键名使用 `FBE_CORE_KEYWORD_<名称>`。例如“阴世”和“自动”分别使用 `FBE_CORE_KEYWORD_AFTERLIFE`、`FBE_CORE_KEYWORD_AUTOMATIC`；下层 mod 应引用 `FBECore.Scripts.Keywords.FBECoreKeywords` 中的对应字段，不要重新注册同义关键词。`Afterlife`、`OnDraw`、`OnEndOfTurnInHand` 与 `WhileInHand` 是手动标记，不会自动注入卡牌描述；内容本地化应自行写出关键词名称。

`Fleeting`（消无）会显示在卡牌描述末尾，并隐藏原版自动生成的“消耗。”和“虚无。”行；它只是显示合并词，不赋予实际机制。使用它时，卡牌必须手动同时加入 `CardKeyword.Exhaust` 和 `CardKeyword.Ethereal`，例如：`[FBECoreKeywords.Fleeting, CardKeyword.Exhaust, CardKeyword.Ethereal]`。这两个原版关键词仍负责实际效果、关键词识别与悬浮提示。
