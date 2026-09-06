namespace FBECore.Scripts.ContentBlacklist;

/// <summary>
/// 黑名单功能的保守诊断入口。通过 FBECore 的 RitsuLib logger 输出，避免依赖未公开的诊断内部 API。
/// </summary>
internal static class ContentBlacklistDiagnostics
{
	private static readonly object Gate = new();
	private static readonly Dictionary<string, DateTimeOffset> LastWarnings = [];
	private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

	public static void Info(string message)
	{
		Entry.Log.Info($"[ContentBlacklist] {message}");
	}

	public static void WarnThrottled(string key, string message)
	{
		var now = DateTimeOffset.UtcNow;
		lock (Gate)
		{
			if (LastWarnings.TryGetValue(key, out var previous) && now - previous < WarningInterval)
				return;

			LastWarnings[key] = now;
		}

		Entry.Log.Warn($"[ContentBlacklist] {message}");
	}

	public static void Error(string context, Exception exception)
	{
		Entry.Log.Error($"[ContentBlacklist] {context}\n{exception}");
	}
}
