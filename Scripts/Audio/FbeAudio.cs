using Godot;
using MegaCrit.Sts2.Core.Saves;

namespace FBECore.Audio;

/// <summary>
/// 播放导入的 Godot 音频资源，并遵循原版音量模型（relativeVolume × 通道设置² × Master²）。
/// 资源路径必须使用 <c>res://</c> 或 <c>user://</c>。
/// </summary>
public static class FbeAudio
{
    private const string HostName = "FBECore_AudioHost";
    private static readonly object Sync = new();
    private static readonly Dictionary<string, AudioStream> LoadedStreams = new();
    private static FbeAudioHost? _host;

    public static AudioPlayResult PlayOneShot(string resourcePath, AudioPlaybackOptions? options = null)
    {
        try
        {
            options ??= new AudioPlaybackOptions();
            if (!TryGetStream(resourcePath, out var stream, out var status))
                return new AudioPlayResult(status);

            var host = EnsureHost();
            if (host is null)
                return new AudioPlayResult(AudioPlayStatus.HostUnavailable);

            var oneShotId = Guid.NewGuid().ToString("N");
            host.PlayOneShotDeferred(oneShotId, stream, options.Volume, options.VolumeChannel, options.Pitch,
                GetStartPosition(options.StartPositionSeconds), GetDelay(options.DelaySeconds));
            return new AudioPlayResult(AudioPlayStatus.Queued, new AudioOneShotHandle(oneShotId));
        }
        catch (Exception ex)
        {
            GD.PushError($"[FbeAudio] One-shot request failed: {resourcePath}\n{ex}");
            return new AudioPlayResult(AudioPlayStatus.Failed);
        }
    }

    public static AudioPlayResult PlayRandom(IReadOnlyList<string> resourcePaths,
        AudioPlaybackOptions? options = null)
    {
        if (resourcePaths.Count == 0)
            return new AudioPlayResult(AudioPlayStatus.InvalidPath);

        return PlayOneShot(resourcePaths[Random.Shared.Next(resourcePaths.Count)], options);
    }

    public static AudioLoopHandle? PlayLoop(string resourcePath, AudioLoopOptions? options = null)
    {
        try
        {
            options ??= new AudioLoopOptions();
            if (!TryGetStream(resourcePath, out var stream, out _))
                return null;

            var host = EnsureHost();
            if (host is null)
                return null;

            var loopKey = string.IsNullOrWhiteSpace(options.LoopKey)
                ? $"{resourcePath}:{Guid.NewGuid():N}"
                : options.LoopKey.Trim();
            var loopId = Guid.NewGuid().ToString("N");
            host.PlayLoopDeferred(loopKey, loopId, CreateLoopStream(stream), options.Volume, options.VolumeChannel,
                options.Pitch, options.RestartIfAlreadyPlaying);
            return new AudioLoopHandle(loopKey, loopId);
        }
        catch (Exception ex)
        {
            GD.PushError($"[FbeAudio] Loop request failed: {resourcePath}\n{ex}");
            return null;
        }
    }

    public static bool StopLoop(string loopKey)
    {
        if (string.IsNullOrWhiteSpace(loopKey))
            return false;

        var host = EnsureHost();
        if (host is null)
            return false;

        host.StopLoopDeferred(loopKey.Trim());
        return true;
    }

    /// <summary>
    /// 更新指定循环音频的相对音量，不会重新开始播放。
    /// </summary>
    public static bool SetLoopVolume(string loopKey, float volume)
    {
        if (string.IsNullOrWhiteSpace(loopKey) || !float.IsFinite(volume))
            return false;

        var host = EnsureHost();
        if (host is null)
            return false;

        host.SetLoopVolumeDeferred(loopKey.Trim(), Math.Clamp(volume, 0f, 4f));
        return true;
    }

    public static bool IsLoopPlaying(string loopKey)
    {
        if (string.IsNullOrWhiteSpace(loopKey))
            return false;

        lock (Sync)
            return _host is not null && GodotObject.IsInstanceValid(_host) && _host.IsLoopPlaying(loopKey.Trim());
    }

    internal static bool IsLoopPlaying(string loopKey, string loopId)
    {
        lock (Sync)
            return _host is not null && GodotObject.IsInstanceValid(_host) && _host.IsLoopPlaying(loopKey, loopId);
    }

    internal static bool StopLoop(string loopKey, string loopId)
    {
        lock (Sync)
        {
            if (_host is null || !GodotObject.IsInstanceValid(_host))
                return false;

            _host.StopLoopDeferred(loopKey, loopId);
            return true;
        }
    }

    internal static bool StopOneShot(string oneShotId)
    {
        lock (Sync)
        {
            if (_host is null || !GodotObject.IsInstanceValid(_host))
                return false;

            _host.StopOneShotDeferred(oneShotId);
            return true;
        }
    }

    private static bool TryGetStream(string resourcePath, out AudioStream stream, out AudioPlayStatus status)
    {
        stream = null!;
        status = AudioPlayStatus.InvalidPath;
        var normalizedPath = NormalizeResourcePath(resourcePath);
        if (normalizedPath is null)
            return false;

        lock (Sync)
        {
            if (LoadedStreams.TryGetValue(normalizedPath, out var cached) && GodotObject.IsInstanceValid(cached))
            {
                stream = cached;
                status = AudioPlayStatus.Queued;
                return true;
            }

            LoadedStreams.Remove(normalizedPath);
            if (!ResourceLoader.Exists(normalizedPath))
            {
                status = AudioPlayStatus.ResourceNotFound;
                GD.PushWarning($"[FbeAudio] Audio resource not found: {normalizedPath}");
                return false;
            }

            stream = ResourceLoader.Load<AudioStream>(normalizedPath);
            if (stream is null)
            {
                status = AudioPlayStatus.InvalidResource;
                GD.PushWarning($"[FbeAudio] Resource is not an AudioStream: {normalizedPath}");
                return false;
            }

            LoadedStreams[normalizedPath] = stream;
            status = AudioPlayStatus.Queued;
            return true;
        }
    }

    private static FbeAudioHost? EnsureHost()
    {
        lock (Sync)
        {
            if (_host is not null && GodotObject.IsInstanceValid(_host))
                return _host;

            if (Engine.GetMainLoop() is not SceneTree tree || tree.Root is null)
            {
                GD.PushWarning("[FbeAudio] Audio host is unavailable.");
                return null;
            }

            var existing = tree.Root.GetNodeOrNull<FbeAudioHost>(HostName);
            if (existing is not null && GodotObject.IsInstanceValid(existing))
                return _host = existing;

            _host = new FbeAudioHost { Name = HostName };
            tree.Root.AddChild(_host);
            return _host;
        }
    }

    private static string? NormalizeResourcePath(string resourcePath)
    {
        if (string.IsNullOrWhiteSpace(resourcePath))
            return null;

        var normalizedPath = resourcePath.Replace('\\', '/').Trim();
        return normalizedPath.StartsWith("res://", StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith("user://", StringComparison.OrdinalIgnoreCase)
            ? normalizedPath
            : null;
    }

    private static AudioStream CreateLoopStream(AudioStream stream)
    {
        var loopStream = stream.Duplicate() as AudioStream ?? stream;
        switch (loopStream)
        {
            case AudioStreamOggVorbis ogg:
                ogg.Loop = true;
                break;
            case AudioStreamMP3 mp3:
                mp3.Loop = true;
                break;
            case AudioStreamWav wav:
                wav.LoopMode = AudioStreamWav.LoopModeEnum.Forward;
                break;
        }

        return loopStream;
    }

    internal static AudioVolumeSettings GetVolumeSettings()
    {
        var settings = SaveManager.Instance.SettingsSave;
        return new AudioVolumeSettings(
            settings.VolumeSfx,
            settings.VolumeBgm,
            settings.VolumeAmbience);
    }

    /// <summary>
    /// 计算应设置到 AudioStreamPlayer 的线性音量。
    /// 原版 FMOD/NDebugAudioManager 的音量模型为：单个音效音量 × 通道设置² × Master²。
    /// FBECore 将播放器挂到 Master bus，Master² 已由该总线统一处理，因此这里只需要再乘上对应通道设置的平方。
    /// </summary>
    internal static float GetFinalVolume(float relativeVolume, AudioVolumeChannel volumeChannel,
        AudioVolumeSettings settings)
    {
        var channelVolume = volumeChannel switch
        {
            AudioVolumeChannel.Bgm => settings.Bgm,
            AudioVolumeChannel.Ambience => settings.Ambience,
            _ => settings.Sfx,
        };
        return Math.Clamp(relativeVolume, 0f, 4f) * Math.Clamp(channelVolume * channelVolume, 0f, 1f);
    }

    private static float GetStartPosition(float startPositionSeconds)
    {
        return float.IsFinite(startPositionSeconds) ? Math.Max(startPositionSeconds, 0f) : 0f;
    }

    private static float GetDelay(float delaySeconds)
    {
        return float.IsFinite(delaySeconds) ? Math.Max(delaySeconds, 0f) : 0f;
    }
}

internal readonly record struct AudioVolumeSettings(float Sfx, float Bgm, float Ambience);

/// <summary>
/// Selects the original game's non-master volume control applied to an imported audio stream.
/// The master-volume setting always applies in addition to the selected channel.
/// </summary>
public enum AudioVolumeChannel
{
    Sfx,
    Bgm,
    Ambience,
}

public enum AudioPlayStatus
{
    Queued,
    InvalidPath,
    ResourceNotFound,
    InvalidResource,
    HostUnavailable,
    Failed,
}

public readonly record struct AudioPlayResult
{
    public AudioPlayStatus Status { get; init; }
    public AudioOneShotHandle? Handle { get; init; }

    public bool Accepted => Status == AudioPlayStatus.Queued;

    public AudioPlayResult(AudioPlayStatus status)
    {
        Status = status;
    }

    public AudioPlayResult(AudioPlayStatus status, AudioOneShotHandle? handle)
    {
        Status = status;
        Handle = handle;
    }

    public void Deconstruct(out AudioPlayStatus status)
    {
        status = Status;
    }
}

public class AudioPlaybackOptions
{
    public float Volume { get; init; } = 1f;
    public float Pitch { get; init; } = 1f;

    /// <summary>
    /// 选择该音频对应的原版音量通道。默认使用 SFX 以保持向后兼容。
    /// Master 音量始终会额外应用，遵循原版的平方音量模型。
    /// </summary>
    public AudioVolumeChannel VolumeChannel { get; init; } = AudioVolumeChannel.Sfx;

    /// <summary>
    /// The position, in seconds, at which one-shot playback begins. Negative and non-finite values start at 0.
    /// This option also applies to <see cref="FbeAudio.PlayRandom"/>.
    /// </summary>
    public float StartPositionSeconds { get; init; }

    /// <summary>
    /// The delay, in seconds, before one-shot playback begins. Negative and non-finite values play immediately.
    /// This option also applies to <see cref="FbeAudio.PlayRandom"/>.
    /// </summary>
    public float DelaySeconds { get; init; }
}

public sealed class AudioLoopOptions : AudioPlaybackOptions
{
    /// <summary>
    /// A mod-qualified key such as <c>my_mod.ambience</c>. Omit it when the returned handle is sufficient.
    /// </summary>
    public string? LoopKey { get; init; }

    public bool RestartIfAlreadyPlaying { get; init; }
}

public sealed class AudioLoopHandle : IDisposable
{
    private readonly string _loopKey;
    private readonly string _loopId;
    private bool _disposed;

    internal AudioLoopHandle(string loopKey, string loopId)
    {
        _loopKey = loopKey;
        _loopId = loopId;
    }

    public bool IsPlaying => !_disposed && FbeAudio.IsLoopPlaying(_loopKey, _loopId);

    public bool TryStop()
    {
        if (_disposed)
            return false;

        _disposed = true;
        return FbeAudio.StopLoop(_loopKey, _loopId);
    }

    public void Dispose()
    {
        TryStop();
    }
}

public sealed class AudioOneShotHandle : IDisposable
{
    private readonly string _oneShotId;
    private bool _disposed;

    internal AudioOneShotHandle(string oneShotId)
    {
        _oneShotId = oneShotId;
    }

    /// <summary>
    /// Cancels delayed playback or stops playback that has already started.
    /// </summary>
    public bool TryStop()
    {
        if (_disposed)
            return false;

        _disposed = true;
        return FbeAudio.StopOneShot(_oneShotId);
    }

    public void Dispose()
    {
        TryStop();
    }
}

internal partial class FbeAudioHost : Node
{
    // 使用 Master bus：原版已通过 DebugAudio.SetMasterAudioVolume 将其设为 Master²，
    // 因此 FBECore 只需在播放器层级补偿各通道设置²，即可复现原版的 relativeVolume × channel² × Master² 模型。
    private static readonly StringName MasterBus = new("Master");
    private readonly Dictionary<string, LoopPlayer> _loopPlayers = new();
    private readonly Dictionary<string, OneShotPlayer> _oneShotPlayers = new();
    private AudioVolumeSettings _lastVolumeSettings;
    private bool _hasVolumeSettings;

    public void PlayOneShotDeferred(string oneShotId, AudioStream stream, float relativeVolume,
        AudioVolumeChannel volumeChannel, float pitch, float startPosition, float delay)
    {
        CallDeferred(nameof(PlayOneShot), oneShotId, stream, relativeVolume, (int)volumeChannel, pitch,
            startPosition, delay);
    }

    public void PlayLoopDeferred(string loopKey, string loopId, AudioStream stream, float relativeVolume,
        AudioVolumeChannel volumeChannel, float pitch, bool restartIfAlreadyPlaying)
    {
        CallDeferred(nameof(PlayLoop), loopKey, loopId, stream, relativeVolume, (int)volumeChannel, pitch,
            restartIfAlreadyPlaying);
    }

    public override void _Process(double delta)
    {
        if (_loopPlayers.Count == 0 && _oneShotPlayers.Count == 0)
            return;

        var currentVolumeSettings = FbeAudio.GetVolumeSettings();
        if (_hasVolumeSettings && currentVolumeSettings == _lastVolumeSettings)
            return;

        _lastVolumeSettings = currentVolumeSettings;
        _hasVolumeSettings = true;
        foreach (var loop in _loopPlayers.Values)
            ApplyVolume(loop.Player, loop.RelativeVolume, loop.VolumeChannel, currentVolumeSettings);
        foreach (var oneShot in _oneShotPlayers.Values)
            ApplyVolume(oneShot.Player, oneShot.RelativeVolume, oneShot.VolumeChannel, currentVolumeSettings);
    }

    public void StopLoopDeferred(string loopKey)
    {
        CallDeferred(nameof(StopLoopByKey), loopKey);
    }

    public void SetLoopVolumeDeferred(string loopKey, float relativeVolume)
    {
        CallDeferred(nameof(SetLoopVolume), loopKey, relativeVolume);
    }

    public void StopLoopDeferred(string loopKey, string loopId)
    {
        CallDeferred(nameof(StopLoopByHandle), loopKey, loopId);
    }

    public void StopOneShotDeferred(string oneShotId)
    {
        CallDeferred(nameof(StopOneShot), oneShotId);
    }

    public bool IsLoopPlaying(string loopKey)
    {
        return _loopPlayers.TryGetValue(loopKey, out var loop) &&
               GodotObject.IsInstanceValid(loop.Player) &&
               loop.Player.Playing;
    }

    public bool IsLoopPlaying(string loopKey, string loopId)
    {
        return _loopPlayers.TryGetValue(loopKey, out var loop) &&
               loop.Id == loopId &&
               GodotObject.IsInstanceValid(loop.Player) &&
               loop.Player.Playing;
    }

    public void PlayOneShot(string oneShotId, AudioStream stream, float relativeVolume, int volumeChannel,
        float pitch, float startPosition, float delay)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(stream))
                return;

            var parsedVolumeChannel = (AudioVolumeChannel)volumeChannel;
            var player = CreatePlayer(stream, relativeVolume, parsedVolumeChannel, pitch);
            _oneShotPlayers[oneShotId] = new OneShotPlayer(player, relativeVolume, parsedVolumeChannel);
            AddChild(player);
            player.Finished += () => ReleaseOneShot(oneShotId, false);
            if (delay > 0f)
            {
                var timer = GetTree().CreateTimer(delay);
                timer.Timeout += () => StartOneShot(oneShotId, startPosition);
                return;
            }

            StartOneShot(oneShotId, startPosition);
        }
        catch (Exception ex)
        {
            ReleaseOneShot(oneShotId, true);
            GD.PushError($"[FbeAudio] One-shot playback failed.\n{ex}");
        }
    }

    public void PlayLoop(string loopKey, string loopId, AudioStream stream, float relativeVolume, int volumeChannel,
        float pitch, bool restartIfAlreadyPlaying)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(stream))
                return;

            if (_loopPlayers.TryGetValue(loopKey, out var existing))
            {
                if (GodotObject.IsInstanceValid(existing.Player))
                {
                    if (existing.Player.Playing && !restartIfAlreadyPlaying)
                        return;

                    existing.Player.Stop();
                    existing.Player.QueueFree();
                }

                _loopPlayers.Remove(loopKey);
            }

            var parsedVolumeChannel = (AudioVolumeChannel)volumeChannel;
            var player = CreatePlayer(stream, relativeVolume, parsedVolumeChannel, pitch);
            _loopPlayers[loopKey] = new LoopPlayer(loopId, player, relativeVolume, parsedVolumeChannel);
            AddChild(player);
            player.Play();

            if (player.Playing)
                return;

            _loopPlayers.Remove(loopKey);
            player.QueueFree();
        }
        catch (Exception ex)
        {
            GD.PushError($"[FbeAudio] Loop playback failed: {loopKey}\n{ex}");
        }
    }

    public void StopLoopByKey(string loopKey)
    {
        if (_loopPlayers.Remove(loopKey, out var loop) && GodotObject.IsInstanceValid(loop.Player))
        {
            loop.Player.Stop();
            loop.Player.QueueFree();
        }
    }

    public void SetLoopVolume(string loopKey, float relativeVolume)
    {
        if (!_loopPlayers.TryGetValue(loopKey, out var loop) || !GodotObject.IsInstanceValid(loop.Player))
            return;

        loop = loop with { RelativeVolume = relativeVolume };
        _loopPlayers[loopKey] = loop;
        ApplyVolume(loop.Player, loop.RelativeVolume, loop.VolumeChannel, FbeAudio.GetVolumeSettings());
    }

    public void StopLoopByHandle(string loopKey, string loopId)
    {
        if (_loopPlayers.TryGetValue(loopKey, out var loop) && loop.Id == loopId)
            StopLoopByKey(loopKey);
    }

    public void StopOneShot(string oneShotId)
    {
        ReleaseOneShot(oneShotId, true);
    }

    private void StartOneShot(string oneShotId, float startPosition)
    {
        if (!_oneShotPlayers.TryGetValue(oneShotId, out var oneShot))
            return;

        var player = oneShot.Player;

        if (!GodotObject.IsInstanceValid(player))
        {
            _oneShotPlayers.Remove(oneShotId);
            return;
        }

        player.Play(startPosition);
        if (!player.Playing)
            ReleaseOneShot(oneShotId, false);
    }

    private void ReleaseOneShot(string oneShotId, bool stop)
    {
        if (!_oneShotPlayers.Remove(oneShotId, out var oneShot) || !GodotObject.IsInstanceValid(oneShot.Player))
            return;

        var player = oneShot.Player;

        if (stop && player.Playing)
            player.Stop();

        player.QueueFree();
    }

    private static AudioStreamPlayer CreatePlayer(AudioStream stream, float relativeVolume,
        AudioVolumeChannel volumeChannel, float pitch)
    {
        var player = new AudioStreamPlayer
        {
            Stream = stream,
            PitchScale = pitch,
            Bus = MasterBus,
        };
        ApplyVolume(player, relativeVolume, volumeChannel, FbeAudio.GetVolumeSettings());
        return player;
    }

    private static void ApplyVolume(AudioStreamPlayer player, float relativeVolume, AudioVolumeChannel volumeChannel,
        AudioVolumeSettings volumeSettings)
    {
        var finalVolume = FbeAudio.GetFinalVolume(relativeVolume, volumeChannel, volumeSettings);
        player.VolumeDb = finalVolume <= 0f ? -80f : Mathf.LinearToDb(finalVolume);
    }

    private sealed record LoopPlayer(string Id, AudioStreamPlayer Player, float RelativeVolume,
        AudioVolumeChannel VolumeChannel);

    private sealed record OneShotPlayer(AudioStreamPlayer Player, float RelativeVolume,
        AudioVolumeChannel VolumeChannel);
}
