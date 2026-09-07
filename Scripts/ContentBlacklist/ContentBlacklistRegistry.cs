using System.Security.Cryptography;
using System.Text;

namespace FBECore.Scripts.ContentBlacklist;

/// <summary>
/// 管理多个模组来源提交的内容黑名单，并向自然生成补丁提供无锁读取快照。
/// </summary>
/// <remarks>
/// <para>只有已经由目标模组登记到目录的内容会被实际过滤，避免错误的 ID 影响原版或未接入的模组。</para>
/// <para>联机时可通过 <see cref="TryApplyHostAuthoritativeSnapshot"/> 让所有客户端使用房主的最终并集；
/// 此状态不会写回本地配置。</para>
/// </remarks>
public static class ContentBlacklistRegistry
{
	private static readonly object Gate = new();
	private static readonly Dictionary<string, HashSet<ContentBlacklistContent>> Catalogs =
		new(StringComparer.Ordinal);
	private static readonly Dictionary<ContributionKey, ContributionState> Contributions = [];
	private static readonly HashSet<string> HostSynchronizedTargets = new(StringComparer.Ordinal);
	private static string? ActiveSessionKey;
	private static long ActiveSessionRevision = -1;
	private static Dictionary<string, HashSet<ContentBlacklistContent>>? ActiveSessionSnapshots;

	private static EffectiveState _effective = EffectiveState.Empty;
	private static bool _multiplayerBypass;

	// 仅覆盖当前联机会话的有效状态；保留所有本地贡献，退出后原样恢复。
	internal static void SetMultiplayerBypass(bool enabled)
	{
		lock (Gate)
		{
			_multiplayerBypass = enabled;
			RebuildEffectiveState();
		}
	}

	/// <summary>
	/// 本地来源黑名单变化后触发。仅供 FBECore 的联机同步层监听。
	/// </summary>
	internal static event Action? LocalPolicyChanged;

	internal static bool HasHostSynchronizedTargets
	{
		get
		{
			lock (Gate)
				return HostSynchronizedTargets.Count > 0;
		}
	}

	/// <summary>
	/// 在内容模型完成注册后登记该模组可以被控制的内容目录。
	/// 重复调用会合并目录，适合多处注册同一目标模组的内容。
	/// </summary>
	public static void RegisterCatalog(string targetModId, IEnumerable<ContentBlacklistContent> content)
	{
		var normalizedTargetModId = NormalizeModId(targetModId, nameof(targetModId));
		ArgumentNullException.ThrowIfNull(content);
		var normalizedContent = NormalizeContent(content);

		lock (Gate)
		{
			if (!Catalogs.TryGetValue(normalizedTargetModId, out var catalog))
			{
				catalog = [];
				Catalogs.Add(normalizedTargetModId, catalog);
			}

			var added = 0;
			foreach (var entry in normalizedContent)
			{
				if (catalog.Add(entry))
				{
					added++;
				}
			}

			RebuildEffectiveState();
			if (added > 0)
				ContentBlacklistDiagnostics.Info(
					$"Registered {added} controllable item(s) for target '{normalizedTargetModId}'.");
		}
	}

	/// <summary>
	/// 获取目标模组当前已登记的内容目录及其稳定指纹。
	/// </summary>
	public static ContentBlacklistCatalogInfo GetCatalogInfo(string targetModId)
	{
		var normalizedTargetModId = NormalizeModId(targetModId, nameof(targetModId));
		lock (Gate)
		{
			return GetCatalogInfoUnsafe(normalizedTargetModId);
		}
	}

	/// <summary>
	/// 为已登记目录启用房主权威联机同步。启用后，客户端在联机中只使用房主快照。
	/// </summary>
	public static void EnableHostAuthoritativeSync(string targetModId)
	{
		var normalizedTargetModId = NormalizeModId(targetModId, nameof(targetModId));
		var changed = false;
		lock (Gate)
		{
			if (!Catalogs.ContainsKey(normalizedTargetModId))
				throw new InvalidOperationException(
					$"目标模组 '{normalizedTargetModId}' 必须先登记内容黑名单目录，再启用联机同步。");

			changed = HostSynchronizedTargets.Add(normalizedTargetModId);
		}

		if (changed)
		{
			ContentBlacklistDiagnostics.Info(
				$"Enabled host-authoritative synchronization for target '{normalizedTargetModId}'.");
			LocalPolicyChanged?.Invoke();
		}
	}

	/// <summary>
	/// 整体替换一个来源对目标模组的禁用项。内容会与其他来源的禁用项取并集。
	/// </summary>
	public static ContentBlacklistUpdateResult ReplaceContribution(ContentBlacklistContribution contribution)
	{
		ArgumentNullException.ThrowIfNull(contribution);
		var targetModId = NormalizeModId(contribution.TargetModId, nameof(contribution.TargetModId));
		var source = contribution.Source.Normalize();
		if (contribution.Revision < 0)
			throw new ArgumentOutOfRangeException(nameof(contribution), "黑名单版本号不能为负数。");
		ArgumentNullException.ThrowIfNull(contribution.DisabledContent);
		var disabled = NormalizeContent(contribution.DisabledContent);
		var key = new ContributionKey(targetModId, source);

		ContentBlacklistUpdateResult result;
		lock (Gate)
		{
			if (Contributions.TryGetValue(key, out var previous) && contribution.Revision <= previous.Revision)
				return ContentBlacklistUpdateResult.IgnoredStaleRevision;

			var unknown = disabled.Where(item => !IsKnownForTarget(targetModId, item)).ToArray();
			if (unknown.Length > 0)
			{
				ContentBlacklistDiagnostics.WarnThrottled(
					$"unknown:{targetModId}:{source.SourceModId}:{source.SourceKey}",
					$"Source '{source.SourceModId}/{source.SourceKey}' submitted {unknown.Length} item(s) not in " +
					$"target '{targetModId}' catalog. They are retained for diagnostics but are not filtered: " +
					$"{string.Join(", ", unknown.Select(FormatContent))}.");
			}

			Contributions[key] = new ContributionState(contribution.Revision, disabled);
			RebuildEffectiveState();
			ContentBlacklistDiagnostics.Info(
				$"Applied source '{source.SourceModId}/{source.SourceKey}' revision {contribution.Revision} " +
				$"for target '{targetModId}' ({disabled.Count} requested disabled item(s)).");
			result = ContentBlacklistUpdateResult.Applied;
		}

		LocalPolicyChanged?.Invoke();
		return result;
	}

	/// <summary>
	/// 原子地整体替换多个目标模组的黑名单贡献。
	/// 所有输入会在修改注册表前完成校验；成功提交的贡献只重建一次有效状态，并只发出一次本地策略变更通知。
	/// 适用于一个设置操作同时影响多个内容来源的场景，避免重复重建状态和重复联机同步。
	/// </summary>
	/// <returns>实际应用的贡献数量；版本过期的贡献不会计入该值。</returns>
	public static int ReplaceContributions(IEnumerable<ContentBlacklistContribution> contributions)
	{
		ArgumentNullException.ThrowIfNull(contributions);
		var prepared = contributions.Select(PrepareContribution).ToArray();
		if (prepared.Length == 0)
			return 0;

		var duplicate = prepared.GroupBy(static item => item.Key).FirstOrDefault(static group => group.Count() > 1);
		if (duplicate is not null)
			throw new ArgumentException(
				$"批量黑名单提交包含重复来源：'{duplicate.Key.TargetModId}' / " +
				$"'{duplicate.Key.Source.SourceModId}/{duplicate.Key.Source.SourceKey}'。",
				nameof(contributions));

		var applied = 0;
		lock (Gate)
		{
			foreach (var item in prepared)
			{
				if (Contributions.TryGetValue(item.Key, out var previous) && item.Revision <= previous.Revision)
					continue;

				var unknown = item.Disabled.Where(content => !IsKnownForTarget(item.TargetModId, content)).ToArray();
				if (unknown.Length > 0)
				{
					ContentBlacklistDiagnostics.WarnThrottled(
						$"unknown:{item.TargetModId}:{item.Source.SourceModId}:{item.Source.SourceKey}",
						$"Source '{item.Source.SourceModId}/{item.Source.SourceKey}' submitted {unknown.Length} item(s) not in " +
						$"target '{item.TargetModId}' catalog. They are retained for diagnostics but are not filtered: " +
						$"{string.Join(", ", unknown.Select(FormatContent))}.");
				}

				Contributions[item.Key] = new ContributionState(item.Revision, item.Disabled);
				applied++;
			}

			if (applied > 0)
				RebuildEffectiveState();
		}

		if (applied > 0)
		{
			ContentBlacklistDiagnostics.Info($"Applied {applied} content-blacklist contribution(s) atomically.");
			LocalPolicyChanged?.Invoke();
		}

		return applied;
	}

	/// <summary>
	/// 清除一个来源的全部禁用项。传入的版本号仍必须大于该来源当前版本号。
	/// </summary>
	public static ContentBlacklistUpdateResult ClearContribution(
		string targetModId,
		ContentBlacklistSource source,
		long revision)
	{
		return ReplaceContribution(new ContentBlacklistContribution(targetModId, source, revision, []));
	}

	/// <summary>
	/// 清除指定模组作为来源提交的所有黑名单，不影响其他来源。
	/// </summary>
	public static int ClearAllContributionsFrom(string sourceModId)
	{
		var normalizedSourceModId = NormalizeModId(sourceModId, nameof(sourceModId));
		var removedCount = 0;
		lock (Gate)
		{
			var keys = Contributions.Keys
				.Where(key => string.Equals(key.Source.SourceModId, normalizedSourceModId, StringComparison.Ordinal))
				.ToArray();
			foreach (var key in keys)
				Contributions.Remove(key);

			if (keys.Length > 0)
			{
				RebuildEffectiveState();
				removedCount = keys.Length;
				ContentBlacklistDiagnostics.Info(
					$"Cleared {keys.Length} contribution source(s) from '{normalizedSourceModId}'.");
			}

			if (removedCount == 0)
				return 0;
		}

		LocalPolicyChanged?.Invoke();
		return removedCount;
	}

	/// <summary>
	/// 获取当前本地来源叠加后的有效禁用项，可由房主作为联机权威快照发送。
	/// </summary>
	public static ContentBlacklistSnapshot CaptureEffectiveSnapshot(long revision)
	{
		if (revision < 0)
			throw new ArgumentOutOfRangeException(nameof(revision));

		var state = Volatile.Read(ref _effective);
		return new ContentBlacklistSnapshot(revision, state.Disabled.OrderBy(FormatContent, StringComparer.Ordinal).ToArray());
	}

	/// <summary>
	/// 为所有已启用房主权威同步的目标生成联机快照。该方法始终基于房主的本地来源并集，
	/// 不会将客户端会话覆盖层重新发送出去。
	/// </summary>
	public static ContentBlacklistSessionSnapshot CaptureHostAuthoritativeSnapshot(long revision)
	{
		if (revision < 0)
			throw new ArgumentOutOfRangeException(nameof(revision));

		lock (Gate)
		{
			var targets = HostSynchronizedTargets
				.OrderBy(static target => target, StringComparer.Ordinal)
				.Select(target =>
				{
					var catalog = GetCatalogInfoUnsafe(target);
					var disabled = GetLocalDisabledForTarget(target)
						.OrderBy(FormatContent, StringComparer.Ordinal)
						.ToArray();
					return new ContentBlacklistTargetSnapshot(target, catalog.Fingerprint, disabled);
				})
				.ToArray();
			return new ContentBlacklistSessionSnapshot(revision, targets);
		}
	}

	/// <summary>
	/// 原子地验证并应用一个房主权威快照。任何目录指纹、目标集合或内容 ID 不匹配都会拒绝整份快照。
	/// </summary>
	public static bool TryApplyHostAuthoritativeSnapshot(
		string sessionKey,
		ContentBlacklistSessionSnapshot snapshot,
		out string error)
	{
		var normalizedSessionKey = NormalizeSessionKey(sessionKey);
		ArgumentNullException.ThrowIfNull(snapshot);
		if (snapshot.Revision < 0)
			throw new ArgumentOutOfRangeException(nameof(snapshot), "会话黑名单版本号不能为负数。");
		ArgumentNullException.ThrowIfNull(snapshot.Targets);

		lock (Gate)
		{
			if (string.Equals(ActiveSessionKey, normalizedSessionKey, StringComparison.Ordinal) &&
			    snapshot.Revision <= ActiveSessionRevision)
			{
				error = "stale_revision";
				return false;
			}

			var targetStates = new Dictionary<string, HashSet<ContentBlacklistContent>>(StringComparer.Ordinal);
			var receivedTargets = new HashSet<string>(StringComparer.Ordinal);
			foreach (var targetSnapshot in snapshot.Targets)
			{
				if (string.IsNullOrWhiteSpace(targetSnapshot.TargetModId))
				{
					error = "invalid_target";
					return false;
				}

				var targetModId = targetSnapshot.TargetModId.Trim();
				if (!receivedTargets.Add(targetModId) || !HostSynchronizedTargets.Contains(targetModId))
				{
					error = $"unexpected_target:{targetModId}";
					return false;
				}

				var catalog = GetCatalogInfoUnsafe(targetModId);
				if (!string.Equals(catalog.Fingerprint, targetSnapshot.CatalogFingerprint, StringComparison.Ordinal))
				{
					error = $"catalog_mismatch:{targetModId}";
					return false;
				}

				var disabled = NormalizeContent(targetSnapshot.DisabledContent);
				if (disabled.Any(item => !IsKnownForTarget(targetModId, item)))
				{
					error = $"unknown_content:{targetModId}";
					return false;
				}

				targetStates.Add(targetModId, disabled);
			}

			if (!receivedTargets.SetEquals(HostSynchronizedTargets))
			{
				error = "target_set_mismatch";
				return false;
			}

			ActiveSessionKey = normalizedSessionKey;
			ActiveSessionRevision = snapshot.Revision;
			ActiveSessionSnapshots = targetStates;
			RebuildEffectiveState();
			error = string.Empty;
			ContentBlacklistDiagnostics.Info(
				$"Applied host-authoritative session '{normalizedSessionKey}' revision {snapshot.Revision} " +
				$"for {targetStates.Count} target(s).");
			return true;
		}
	}

	/// <summary>
	/// 结束联机会话并恢复本地来源叠加后的黑名单。
	/// </summary>
	public static bool ClearAuthoritativeSessionSnapshot(string sessionKey)
	{
		var normalizedSessionKey = NormalizeSessionKey(sessionKey);
		lock (Gate)
		{
			var removed = string.Equals(ActiveSessionKey, normalizedSessionKey, StringComparison.Ordinal);
			if (removed)
			{
				ActiveSessionKey = null;
				ActiveSessionRevision = -1;
				ActiveSessionSnapshots = null;
				RebuildEffectiveState();
				ContentBlacklistDiagnostics.Info(
					$"Cleared authoritative session snapshot '{normalizedSessionKey}'.");
			}

			return removed;
		}
	}

	/// <summary>
	/// 判断一个已登记内容是否正被当前有效黑名单禁用。
	/// </summary>
	public static bool IsDisabled(ContentBlacklistKind kind, string contentId)
	{
		if (!Enum.IsDefined(kind) || string.IsNullOrWhiteSpace(contentId))
			return false;

		return Volatile.Read(ref _effective).Disabled.Contains(new ContentBlacklistContent(kind, contentId));
	}

	/// <summary>
	/// 获取本地模式下禁用指定内容的来源。联机权威快照激活时返回会话来源。
	/// </summary>
	public static IReadOnlyList<ContentBlacklistSource> GetBlockingSources(ContentBlacklistContent content)
	{
		var normalized = content.Normalize();
		lock (Gate)
		{
			if (_multiplayerBypass)
				return [];
			if (IsDisabledByActiveSession(normalized))
				return [new ContentBlacklistSource(Entry.ModId, "authoritative_session")];

			return Contributions
				.Where(pair => pair.Value.Disabled.Contains(normalized) && IsKnownForTarget(pair.Key.TargetModId, normalized))
				.Select(pair => pair.Key.Source)
				.Distinct()
				.OrderBy(source => source.SourceModId, StringComparer.Ordinal)
				.ThenBy(source => source.SourceKey, StringComparer.Ordinal)
				.ToArray();
		}
	}

	internal static IEnumerable<TModel> Filter<TModel>(
		IEnumerable<TModel> candidates,
		ContentBlacklistKind kind,
		Func<TModel, string> getContentId)
	{
		ArgumentNullException.ThrowIfNull(candidates);
		ArgumentNullException.ThrowIfNull(getContentId);
		// 筛选失败时仍须返回同一批候选项；先物化以避免一次性 IEnumerable 被重复枚举。
		var materializedCandidates = candidates as TModel[] ?? candidates.ToArray();
		var disabled = Volatile.Read(ref _effective).Disabled;
		if (disabled.Count == 0)
			return materializedCandidates;

		try
		{
			return materializedCandidates.Where(candidate => !disabled.Contains(new ContentBlacklistContent(kind, getContentId(candidate)))).ToArray();
		}
		catch (Exception exception)
		{
			ContentBlacklistDiagnostics.Error($"Failed to filter {kind} candidates; retaining the original sequence.", exception);
			return materializedCandidates;
		}
	}

	private static void RebuildEffectiveState()
	{
		if (_multiplayerBypass)
		{
			Volatile.Write(ref _effective, EffectiveState.Empty);
			return;
		}
		var disabled = new HashSet<ContentBlacklistContent>();
		foreach (var targetModId in Catalogs.Keys)
		{
			if (HostSynchronizedTargets.Contains(targetModId) &&
			    ActiveSessionSnapshots is not null &&
			    ActiveSessionSnapshots.TryGetValue(targetModId, out var sessionDisabled))
			{
				disabled.UnionWith(sessionDisabled);
				continue;
			}

			disabled.UnionWith(GetLocalDisabledForTarget(targetModId));
		}

		Volatile.Write(ref _effective, new EffectiveState(disabled));
	}

	private static bool IsKnownForTarget(string targetModId, ContentBlacklistContent content)
	{
		return Catalogs.TryGetValue(targetModId, out var catalog) && catalog.Contains(content);
	}

	private static ContentBlacklistCatalogInfo GetCatalogInfoUnsafe(string targetModId)
	{
		if (!Catalogs.TryGetValue(targetModId, out var catalog))
			throw new KeyNotFoundException($"目标模组 '{targetModId}' 尚未登记内容黑名单目录。");

		var ordered = catalog.OrderBy(FormatContent, StringComparer.Ordinal).ToArray();
		return new ContentBlacklistCatalogInfo(targetModId, ComputeCatalogFingerprint(ordered), ordered);
	}

	private static HashSet<ContentBlacklistContent> GetLocalDisabledForTarget(string targetModId)
	{
		var disabled = new HashSet<ContentBlacklistContent>();
		foreach (var contribution in Contributions)
		{
			if (!string.Equals(contribution.Key.TargetModId, targetModId, StringComparison.Ordinal))
				continue;

			foreach (var content in contribution.Value.Disabled)
			{
				if (IsKnownForTarget(targetModId, content))
					disabled.Add(content);
			}
		}

		return disabled;
	}

	private static bool IsDisabledByActiveSession(ContentBlacklistContent content)
	{
		if (ActiveSessionSnapshots is null)
			return false;

		return HostSynchronizedTargets.Any(targetModId =>
			IsKnownForTarget(targetModId, content) &&
			ActiveSessionSnapshots.TryGetValue(targetModId, out var disabled) &&
			disabled.Contains(content));
	}

	private static HashSet<ContentBlacklistContent> NormalizeContent(IEnumerable<ContentBlacklistContent> content)
	{
		return content.Select(item => item.Normalize()).ToHashSet();
	}

	private static PreparedContribution PrepareContribution(ContentBlacklistContribution contribution)
	{
		ArgumentNullException.ThrowIfNull(contribution);
		var targetModId = NormalizeModId(contribution.TargetModId, nameof(contribution.TargetModId));
		var source = contribution.Source.Normalize();
		if (contribution.Revision < 0)
			throw new ArgumentOutOfRangeException(nameof(contribution), "黑名单版本号不能为负数。");
		ArgumentNullException.ThrowIfNull(contribution.DisabledContent);
		return new(targetModId, source, contribution.Revision, NormalizeContent(contribution.DisabledContent));
	}

	private static string NormalizeModId(string value, string parameterName)
	{
		if (string.IsNullOrWhiteSpace(value))
			throw new ArgumentException("模组 ID 不能为空。", parameterName);
		return value.Trim();
	}

	private static string NormalizeSessionKey(string value)
	{
		if (string.IsNullOrWhiteSpace(value))
			throw new ArgumentException("会话键不能为空。", nameof(value));
		return value.Trim();
	}

	private static string FormatContent(ContentBlacklistContent content) =>
		$"{content.Kind}:{content.ContentId}";

	private static string ComputeCatalogFingerprint(IEnumerable<ContentBlacklistContent> content)
	{
		var serialized = string.Concat(content.Select(item =>
			$"{(int)item.Kind}:{item.ContentId.Length}:{item.ContentId}\n"));
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
	}

	/// <summary>
	/// 计算当前有效黑名单（本地来源并集或房主权威快照）的确定性哈希，便于联机同步后比对客户端与房主状态是否一致。
	/// </summary>
	internal static string ComputeEffectiveBlacklistHash()
	{
		var state = Volatile.Read(ref _effective);
		var serialized = string.Concat(state.Disabled
			.OrderBy(FormatContent, StringComparer.Ordinal)
			.Select(item => $"{(int)item.Kind}:{item.ContentId.Length}:{item.ContentId}\n"));
		return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
	}

	private readonly record struct ContributionKey(string TargetModId, ContentBlacklistSource Source);
	private sealed record PreparedContribution(string TargetModId, ContentBlacklistSource Source, long Revision,
		HashSet<ContentBlacklistContent> Disabled)
	{
		public ContributionKey Key => new(TargetModId, Source);
	}
	private sealed record ContributionState(long Revision, HashSet<ContentBlacklistContent> Disabled);
	private sealed record EffectiveState(HashSet<ContentBlacklistContent> Disabled)
	{
		public static EffectiveState Empty { get; } = new([]);
	}
}
