namespace FBECore.Scripts.SettingsPreview;

/// <summary>
/// 阻止设置页预览被游戏误记为“已发现”。只在同步创建悬浮提示的极短作用域内启用。
/// </summary>
internal static class SettingsPreviewDiscoveryGuard
{
	[ThreadStatic]
	private static int _suppressionDepth;

	public static bool IsSuppressed => _suppressionDepth > 0;

	public static IDisposable Suppress()
	{
		_suppressionDepth++;
		return new Scope();
	}

	private sealed class Scope : IDisposable
	{
		private bool _disposed;

		public void Dispose()
		{
			if (_disposed)
				return;

			_disposed = true;
			_suppressionDepth--;
		}
	}
}
