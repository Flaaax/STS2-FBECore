using Godot;
using MegaCrit.Sts2.Core.Saves;

namespace FBECore.Audio;

/// <summary>
/// Plays imported Godot audio resources through the game's SFX volume controls.
/// Resource paths must use <c>res://</c> or <c>user://</c>.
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

            host.PlayOneShotDeferred(stream, GetFinalVolume(options.Volume), options.Pitch);
            return new AudioPlayResult(AudioPlayStatus.Queued);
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
        if (resourcePaths is null || resourcePaths.Count == 0)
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
            host.PlayLoopDeferred(loopKey, loopId, CreateLoopStream(stream), GetFinalVolume(options.Volume), options.Pitch,
                options.RestartIfAlreadyPlaying);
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

    private static float GetFinalVolume(float relativeVolume)
    {
        var settings = SaveManager.Instance.SettingsSave;
        return Math.Clamp(relativeVolume, 0f, 4f) *
               Math.Clamp(settings.VolumeMaster * settings.VolumeSfx, 0f, 1f);
    }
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

public readonly record struct AudioPlayResult(AudioPlayStatus Status)
{
    public bool Accepted => Status == AudioPlayStatus.Queued;
}

public class AudioPlaybackOptions
{
    public float Volume { get; init; } = 1f;
    public float Pitch { get; init; } = 1f;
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

internal partial class FbeAudioHost : Node
{
    private static readonly StringName SfxBus = new("SFX");
    private readonly Dictionary<string, LoopPlayer> _loopPlayers = new();

    public void PlayOneShotDeferred(AudioStream stream, float volume, float pitch)
    {
        CallDeferred(nameof(PlayOneShot), stream, volume, pitch);
    }

    public void PlayLoopDeferred(string loopKey, string loopId, AudioStream stream, float volume, float pitch,
        bool restartIfAlreadyPlaying)
    {
        CallDeferred(nameof(PlayLoop), loopKey, loopId, stream, volume, pitch, restartIfAlreadyPlaying);
    }

    public void StopLoopDeferred(string loopKey)
    {
        CallDeferred(nameof(StopLoopByKey), loopKey);
    }

    public void StopLoopDeferred(string loopKey, string loopId)
    {
        CallDeferred(nameof(StopLoopByHandle), loopKey, loopId);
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

    public void PlayOneShot(AudioStream stream, float volume, float pitch)
    {
        try
        {
            if (!GodotObject.IsInstanceValid(stream))
                return;

            var player = CreatePlayer(stream, volume, pitch);
            AddChild(player);
            player.Finished += () =>
            {
                if (GodotObject.IsInstanceValid(player))
                    player.QueueFree();
            };
            player.Play();

            if (!player.Playing)
                player.QueueFree();
        }
        catch (Exception ex)
        {
            GD.PushError($"[FbeAudio] One-shot playback failed.\n{ex}");
        }
    }

    public void PlayLoop(string loopKey, string loopId, AudioStream stream, float volume, float pitch,
        bool restartIfAlreadyPlaying)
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

            var player = CreatePlayer(stream, volume, pitch);
            _loopPlayers[loopKey] = new LoopPlayer(loopId, player);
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

    public void StopLoopByHandle(string loopKey, string loopId)
    {
        if (_loopPlayers.TryGetValue(loopKey, out var loop) && loop.Id == loopId)
            StopLoopByKey(loopKey);
    }

    private static AudioStreamPlayer CreatePlayer(AudioStream stream, float volume, float pitch)
    {
        return new AudioStreamPlayer
        {
            Stream = stream,
            VolumeDb = volume <= 0f ? -80f : Mathf.LinearToDb(volume),
            PitchScale = pitch,
            Bus = SfxBus,
        };
    }

    private sealed record LoopPlayer(string Id, AudioStreamPlayer Player);
}
