# 使用FBECore

## 本地化指南

- 对于Keywords，看ModKeywordCardDescriptionPlacement；为None表示需要手动添加，比如"[gold]消耗时[/gold]，你获得5点格挡“。
为BeforeCardDescription或是其他情况时，一般不用手动添加任何描述。

## 共享关键词使用指南

- **消无**（`FBECoreKeywords.Fleeting`）是显示用的合并关键词，会自动追加在卡牌描述末尾，并隐藏原版自动生成的“消耗。”和“虚无。”描述行。
- 使用消无的卡牌**仍必须手动同时加入** `CardKeyword.Exhaust`（消耗）和 `CardKeyword.Ethereal`（虚无）。消无本身不赋予这两个机制；这两个原版词条负责实际效果、原版/第三方模组的关键词识别，以及对应的悬浮提示。
- 推荐写法：`public override IEnumerable<CardKeyword> CanonicalKeywords => [FBECoreKeywords.Fleeting, CardKeyword.Exhaust, CardKeyword.Ethereal];`

# 开发FBECore

## 一般规则
- 新增或改动代码时，注释用中文

## 关键词制作指南

参阅[本地化指南](#本地化指南)。用户指定描述位置时，需设定正确的ModKeywordCardDescriptionPlacement。
