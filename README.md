# FBE Core

FBE Core 是 FBE 系列模组共用的基础库，提供共享关键词与一些可复用的小型功能。

## 依赖

在模组的 manifest 中声明对 `FBECore` 的依赖，并在项目中按目标游戏版本引用对应的 Runtime DLL。具体的本地引用与分发目录见 [DIST.md](DIST.md)。

```json
"dependencies": [
  { "id": "FBECore", "min_version": "0.1.5" }
]
```

```csharp
using FBECore.Scripts.Keywords;
using FBECore.Audio;
```

## 共享关键词

关键词统一由 `FBECoreKeywords` 提供，避免各模组重复注册同义词：

```csharp
public override IEnumerable<CardKeyword> CanonicalKeywords =>
[
    FBECoreKeywords.Automatic,
    FBECoreKeywords.OnDraw,
];
```

当前包含：`Afterlife`（消耗时）、`Automatic`（自动）、`OnDraw`（抽到时）、`OnEndOfTurnInHand`（留手后）、`WhileInHand`（在手时）和 `Fleeting`（易逝）。除 `Automatic` 外，前几项是显示/标记用关键词，卡牌描述需要自行写出对应文字。

### 易逝

`Fleeting` 会在卡牌描述末尾显示“易逝”，并隐藏原版自动生成的“消耗。”与“虚无。”描述行；它本身**不赋予**消耗或虚无机制。因此必须同时加入原版关键词：

```csharp
public override IEnumerable<CardKeyword> CanonicalKeywords =>
[
    FBECoreKeywords.Fleeting,
    CardKeyword.Exhaust,
    CardKeyword.Ethereal,
];
```

## 音频播放

`FbeAudio` 会通过游戏的 SFX 音量设置播放导入到 Godot 的音频资源。资源路径必须使用 `res://` 或 `user://`。

```csharp
FbeAudio.PlayOneShot("res://MyMod/audio/hit.ogg");

FbeAudio.PlayRandom(
    ["res://MyMod/audio/hit_1.ogg", "res://MyMod/audio/hit_2.ogg"],
    new AudioPlaybackOptions { Volume = 0.8f, Pitch = 1.05f });
```

循环音频可通过返回的句柄停止；建议提供模组前缀的 `LoopKey`，以便需要时按键停止：

```csharp
using var ambience = FbeAudio.PlayLoop(
    "res://MyMod/audio/ambience.ogg",
    new AudioLoopOptions { LoopKey = "my_mod.ambience", Volume = 0.5f });

// 或：FbeAudio.StopLoop("my_mod.ambience");
```

## 悬浮提示中的卡牌轮播

可为卡牌或遗物模型注册一组要预览的卡牌快照。将鼠标悬停在对应模型的提示上时，会自动轮播这些卡牌。

```csharp
using FBECore.Scripts.HoverTips;

CardCarouselPreview.RegisterForModel<MyRelic>(
    relic => relic.StoredCards,
    new CardCarouselPreviewOptions
    {
        SwitchInterval = 0.8,
        ShowInCompendium = false,
    });
```

`getCards` 应返回 `IEnumerable<SerializableCard>`；通常在模组初始化时注册一次。

## 多人候选卡牌同步

当候选卡牌由本地状态生成、但后续要使用共享随机数时，可用 `AuthoritativeCardCandidateSync` 让指定一方生成候选并同步给全部玩家。所有客户端必须以相同的 key 调用并 `await` 结果，再进行随机选择。

```csharp
var key = new CardCandidateSyncKey(
    "my_mod.reward_candidates.v1",
    ownerNetId,
    actionId,
    sourceInstanceId,
    invocationIndex,
    runLocation);

var candidates = await AuthoritativeCardCandidateSync.GetCandidates(
    CardCandidateAuthority.Owner,
    key,
    () => CreateCandidateCards());
```

`FeatureId` 应为稳定且全局唯一的标识；`ActionId`、来源实例、调用序号和地点也必须在各端一致。单人和回放模式下会直接在本地生成候选。

