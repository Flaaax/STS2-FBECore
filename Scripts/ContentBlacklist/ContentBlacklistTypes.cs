namespace FBECore.Scripts.ContentBlacklist;

/// <summary>
/// 表示可由内容黑名单控制的自然生成内容类别。
/// </summary>
public enum ContentBlacklistKind
{
	Card,
	Relic,
	Potion,
	Event,
	Ancient,
	Encounter,
}

/// <summary>
/// 一个稳定的内容标识。<see cref="ContentId"/> 必须与游戏模型的 <c>ModelId.Entry</c> 完全一致。
/// </summary>
public readonly record struct ContentBlacklistContent(ContentBlacklistKind Kind, string ContentId)
{
	internal ContentBlacklistContent Normalize()
	{
		if (!Enum.IsDefined(Kind))
			throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "未知的内容黑名单类别。");
		if (string.IsNullOrWhiteSpace(ContentId))
			throw new ArgumentException("内容 ID 不能为空。", nameof(ContentId));

		return this with { ContentId = ContentId.Trim() };
	}
}

/// <summary>
/// 标识一个可独立替换或清除的黑名单来源。
/// </summary>
/// <param name="SourceModId">提交此来源的模组 ID。</param>
/// <param name="SourceKey">该模组内稳定的来源键，例如 <c>settings</c> 或 <c>balance_preset</c>。</param>
public readonly record struct ContentBlacklistSource(string SourceModId, string SourceKey)
{
	internal ContentBlacklistSource Normalize()
	{
		if (string.IsNullOrWhiteSpace(SourceModId))
			throw new ArgumentException("黑名单来源模组 ID 不能为空。", nameof(SourceModId));
		if (string.IsNullOrWhiteSpace(SourceKey))
			throw new ArgumentException("黑名单来源键不能为空。", nameof(SourceKey));

		return this with
		{
			SourceModId = SourceModId.Trim(),
			SourceKey = SourceKey.Trim(),
		};
	}
}

/// <summary>
/// 某个来源对一个目标模组提交的完整黑名单快照。
/// </summary>
/// <remarks>
/// <para>同一来源的版本号必须单调递增。每次提交都会整体替换该来源的旧内容，而非增量修改。</para>
/// <para>多个来源的禁用项按并集叠加；只要任一来源禁用一个内容，它就是禁用状态。</para>
/// </remarks>
public sealed record ContentBlacklistContribution(
	string TargetModId,
	ContentBlacklistSource Source,
	long Revision,
	IEnumerable<ContentBlacklistContent> DisabledContent);

/// <summary>
/// 已登记内容目录的稳定摘要，可用于在联机握手时验证房主与客户端看到的是同一份可控内容集合。
/// </summary>
public sealed record ContentBlacklistCatalogInfo(
	string TargetModId,
	string Fingerprint,
	IReadOnlyList<ContentBlacklistContent> Content);

/// <summary>
/// 一个目标模组在房主权威会话中的黑名单段，包含用于拒绝目录不一致客户端的目录指纹。
/// </summary>
public sealed record ContentBlacklistTargetSnapshot(
	string TargetModId,
	string CatalogFingerprint,
	IReadOnlyList<ContentBlacklistContent> DisabledContent);

/// <summary>
/// FBECore 在联机中传输的房主权威黑名单快照。
/// </summary>
public sealed record ContentBlacklistSessionSnapshot(
	long Revision,
	IReadOnlyList<ContentBlacklistTargetSnapshot> Targets);

/// <summary>
/// 描述一次黑名单来源替换的结果。
/// </summary>
public enum ContentBlacklistUpdateResult
{
	Applied,
	IgnoredStaleRevision,
}

/// <summary>
/// 表示当前有效黑名单的一份不可变快照，可用于向联机客户端传输房主策略。
/// </summary>
/// <param name="Revision">调用方维护的会话版本号。</param>
/// <param name="DisabledContent">已生效的禁用内容。</param>
public sealed record ContentBlacklistSnapshot(long Revision, IReadOnlyList<ContentBlacklistContent> DisabledContent);
