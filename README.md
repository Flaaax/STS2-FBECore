# FBE Core

FBE Core 是 FBE 系列模组共用的基础库，提供共享关键词与一些可复用的小型功能。

## 依赖

在模组的 manifest 中声明对 `FBECore` 的依赖，并在项目中按目标游戏版本引用对应的 Runtime DLL。具体的本地引用与分发目录见 [DIST.md](DIST.md)。

```json
"dependencies": [
  { "id": "FBECore", "min_version": "0.1.7" }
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

当前包含：`Afterlife`（消耗时）、`Automatic`（自动）、`OnDraw`（抽到时）、`OnEndOfTurnInHand`（留手后）、`WhileInHand`（在手时）和 `Fleeting`（消无）。除 `Automatic` 外，前几项是显示/标记用关键词，卡牌描述需要自行写出对应文字。

### 消无

`Fleeting` 会在卡牌描述末尾显示“消无”，并隐藏原版自动生成的“消耗。”与“虚无。”描述行；它本身**不赋予**消耗或虚无机制。因此必须同时加入原版关键词：

```csharp
public override IEnumerable<CardKeyword> CanonicalKeywords =>
[
    FBECoreKeywords.Fleeting,
    CardKeyword.Exhaust,
    CardKeyword.Ethereal,
];
```

## 音频播放

`FbeAudio` 会通过原版的音效、背景音乐或环境音音量设置播放导入到 Godot 的音频资源；主音量始终同时生效。`VolumeChannel` 默认是 `Sfx`，正在播放的音频会随相应滑块实时更新音量。资源路径必须使用 `res://` 或 `user://`。

```csharp
FbeAudio.PlayOneShot("res://MyMod/audio/hit.ogg");

// 从音频的第 2 秒开始播放。PlayRandom 同样支持此选项。
FbeAudio.PlayOneShot(
    "res://MyMod/audio/voice.ogg",
    new AudioPlaybackOptions { StartPositionSeconds = 2f });

var playback = FbeAudio.PlayOneShot(
    "res://MyMod/audio/voice.ogg",
    new AudioPlaybackOptions { DelaySeconds = 0.5f, StartPositionSeconds = 2f });

// 可在延迟期间或开始播放后随时取消。
playback.Handle?.TryStop();

FbeAudio.PlayRandom(
    ["res://MyMod/audio/hit_1.ogg", "res://MyMod/audio/hit_2.ogg"],
    new AudioPlaybackOptions { Volume = 0.8f, Pitch = 1.05f });
```

`StartPositionSeconds` 与 `DelaySeconds` 的单位都为秒，仅用于一次性播放；二者可叠加，先等待 `DelaySeconds`，再从 `StartPositionSeconds` 开始播放。省略或设为 `0f` 时分别表示不延迟和从开头播放。负数、`NaN` 和无穷值都会按 `0f` 处理。

成功排入播放队列时，`AudioPlayResult.Handle` 会提供 `AudioOneShotHandle`。调用 `TryStop()` 或 `Dispose()` 能在延迟期间取消该音频，或停止已经开始的播放；未成功排队时该句柄为 `null`。

循环音频可通过返回的句柄停止；建议提供模组前缀的 `LoopKey`，以便需要时按键停止：

```csharp
using var ambience = FbeAudio.PlayLoop(
    "res://MyMod/audio/ambience.ogg",
    new AudioLoopOptions
    {
        LoopKey = "my_mod.ambience",
        Volume = 0.5f,
        VolumeChannel = AudioVolumeChannel.Ambience,
    });

// 或：FbeAudio.StopLoop("my_mod.ambience");
```

背景音乐可使用 `VolumeChannel = AudioVolumeChannel.Bgm`；一次性播放同样支持这两个通道。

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

## 内容黑名单

`ContentBlacklistRegistry` 用于让模组以热配置控制**自然生成**的卡牌、遗物、药水、事件、先古之民和遭遇战。先登记该模组拥有的内容目录，再按来源整体替换禁用项；多个来源采用并集语义，只要任一来源禁用，内容即不会进入已覆盖的自然生成池。

```csharp
using FBECore.Scripts.ContentBlacklist;

ContentBlacklistRegistry.RegisterCatalog("MyMod",
[
    new(ContentBlacklistKind.Card, "MY_CARD"),
    new(ContentBlacklistKind.Relic, "MY_RELIC"),
]);

// 只需登记一次；之后由 FBECore 自动负责房主权威同步。
ContentBlacklistRegistry.EnableHostAuthoritativeSync("MyMod");

ContentBlacklistRegistry.ReplaceContribution(new(
    "MyMod",
    new ContentBlacklistSource("MyMod", "settings"),
    Revision: 1,
    DisabledContent: [new(ContentBlacklistKind.Card, "MY_CARD")]));
```

版本号必须对同一来源单调递增；`ClearContribution` 只移除一个来源，`ClearAllContributionsFrom` 只移除该来源模组的贡献。

调用 `EnableHostAuthoritativeSync` 后，FBECore 会在联机大厅自动生成“目录指纹 + 最终黑名单”的房主快照、向新加入和重连玩家补发、要求客户端确认，并在确认完成前阻止新局开始。客户端只使用内存中的房主会话覆盖层；离开会话或运行结束后，Core 自动清除覆盖层并恢复其本地配置。运行开始后该快照被冻结：房主随后修改的本地配置会保留到会话结束后才生效，避免运行中出现不同步。

为保证运行安全，若过滤会使章节必需的事件、遭遇、首领或先古之民候选完全为空，核心会保留原结果并输出节流警告；这通常意味着内容目录或配置组合需要修正。
