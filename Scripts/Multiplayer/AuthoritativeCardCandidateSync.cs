using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;
using STS2RitsuLib.Networking.Sidecar;

namespace FBECore.Scripts.Multiplayer;

/// <summary>
/// Selects which peer supplies a candidate-card snapshot in multiplayer.
/// </summary>
public enum CardCandidateAuthority
{
	/// <summary>
	/// The player identified by <see cref="CardCandidateSyncKey.OwnerNetId"/> supplies the snapshot.
	/// </summary>
	Owner,

	/// <summary>
	/// The multiplayer host supplies the snapshot.
	/// </summary>
	Host,
}

/// <summary>
/// Identifies one authoritative candidate-card snapshot within a deterministic run-context invocation.
/// All peers must use exactly the same values, including <see cref="FeatureId"/> and
/// <see cref="RunLocation"/>.
/// </summary>
/// <param name="FeatureId">A stable, globally unique feature id, such as <c>MyMod.MyFeature.v1</c>.</param>
/// <param name="OwnerNetId">The owner of the effect; this peer is authoritative when using <see cref="CardCandidateAuthority.Owner"/>.</param>
/// <param name="ActionId">The id of the currently running synchronized game action, or a stable
/// sentinel when the caller is a deterministic callback outside the action queue.</param>
/// <param name="SourceInstanceId">A stable id for the card, relic, or other source instance.</param>
/// <param name="InvocationIndex">Distinguishes multiple invocations from the same source in one run context.</param>
/// <param name="Location">The run location containing the invocation.</param>
public readonly record struct CardCandidateSyncKey(
	string FeatureId,
	ulong OwnerNetId,
	uint ActionId,
	uint SourceInstanceId,
	int InvocationIndex,
	RunLocation Location);

/// <summary>
/// Synchronizes an ordered card-candidate snapshot before a shared RNG stream consumes it.
/// </summary>
/// <remarks>
/// <para>
/// In multiplayer, only the selected authority invokes <c>createCandidates</c>. The returned
/// snapshot is broadcast by the host and is returned to every peer in the same order.
/// </para>
/// <para>
/// Await this method before using a shared RNG. This API synchronizes candidate snapshots only;
/// it does not synchronize card previews, card state, or the random result itself.
/// </para>
/// </remarks>
public static class AuthoritativeCardCandidateSync
{
	private const int MaxCandidateCount = ushort.MaxValue;
	private const int MaxFeatureIdBytes = 256;
	private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(30);
	private static readonly object Gate = new();
	private static readonly Dictionary<CardCandidateSyncKey, TaskCompletionSource<IReadOnlyList<SerializableCard>>> Waiters = [];
	private static readonly Dictionary<CardCandidateSyncKey, EarlyMessage> EarlyMessages = [];

	private static readonly RitsuLibSidecarSyncMessageDescriptor<CandidateMessage> Descriptor = new(
		ModuleId: Entry.ModId,
		MessageKey: "authoritative_card_candidates_v1",
		Serialize: Serialize,
		Deserialize: Deserialize,
		Handle: Handle,
		LocationTargeted: true,
		ShouldBuffer: true,
		FailurePolicy: RitsuLibSidecarSyncFailurePolicy.Required,
		BroadcastScope: RitsuLibSidecarSyncBroadcastScope.ReadyPeers,
		DispatchLocalOnBroadcast: true,
		ShouldBroadcast: false);

	internal static void Register()
	{
		RitsuLibSidecarSyncMessages.Register(Descriptor);
	}

	/// <summary>
	/// Gets the ordered candidate-card snapshot selected by <paramref name="authority"/>.
	/// In multiplayer, all peers must call this method with the same <paramref name="key"/>, then
	/// await its result before consuming any shared RNG based on the candidates.
	/// </summary>
	/// <param name="authority">Whether the effect owner or the host supplies the snapshot.</param>
	/// <param name="key">A stable key that uniquely identifies this invocation.</param>
	/// <param name="createCandidates">Creates candidates locally; it is called only on the authoritative peer in multiplayer.</param>
	/// <returns>The authoritative candidates in their original order.</returns>
	public static async Task<IReadOnlyList<SerializableCard>> GetCandidates(
		CardCandidateAuthority authority,
		CardCandidateSyncKey key,
		Func<IReadOnlyList<SerializableCard>> createCandidates)
	{
		ArgumentNullException.ThrowIfNull(createCandidates);
		ValidateKey(key);

		var runManager = RunManager.Instance;
		if (runManager.NetService.Type is NetGameType.Singleplayer or NetGameType.Replay)
			return CreateSnapshot(createCandidates);

		var waiter = GetOrCreateWaiter(key);
		var isAuthority = authority switch
		{
			CardCandidateAuthority.Owner => runManager.NetService.NetId == key.OwnerNetId,
			CardCandidateAuthority.Host => runManager.NetService.Type == NetGameType.Host,
			_ => throw new ArgumentOutOfRangeException(nameof(authority), authority, null),
		};

		if (isAuthority)
		{
			var message = new CandidateMessage(authority, key, CreateSnapshot(createCandidates));
			var sent = runManager.NetService.Type == NetGameType.Host
				? RitsuLibSidecarSyncMessages.Broadcast(runManager, Descriptor, message)
				: RitsuLibSidecarSyncMessages.SendToHost(runManager, Descriptor, message);

			if (!sent)
			{
				var exception = new InvalidOperationException(
					$"Failed to synchronize {key.FeatureId} card candidates with every peer.");
				Entry.Log.Error(exception.Message);
				RemovePending(key);
				throw exception;
			}
		}

		try
		{
			return await waiter.Task.WaitAsync(SyncTimeout);
		}
		catch (TimeoutException exception)
		{
			Entry.Log.Error(
				$"Timed out synchronizing {key.FeatureId} card candidates for action {key.ActionId}.");
			throw new TimeoutException(
				$"Timed out synchronizing {key.FeatureId} card candidates for action {key.ActionId}.",
				exception);
		}
		finally
		{
			RemovePending(key);
		}
	}

	private static Task Handle(RitsuLibSidecarSyncMessageContext<CandidateMessage> context)
	{
		var message = context.Message;
		if (context.Location is not { } location || context.NetService is null)
		{
			Entry.Log.Error(
				$"Rejected invalid {message.Key.FeatureId} card-candidate message from {context.SenderNetId}.");
			return Task.CompletedTask;
		}

		var key = message.Key with { Location = location };
		if (context.NetService.Type == NetGameType.Host &&
		    context.IsHostIngest &&
		    context.SenderNetId != context.NetService.NetId)
		{
			if (message.Authority != CardCandidateAuthority.Owner ||
			    context.SenderNetId != key.OwnerNetId)
			{
				Entry.Log.Error(
					$"Rejected unauthorized {key.FeatureId} card candidates from {context.SenderNetId}.");
				return Task.CompletedTask;
			}

			if (!RitsuLibSidecarSyncMessages.Broadcast(context.NetService, Descriptor, message))
			{
				Entry.Log.Error(
					$"Host failed to broadcast {key.FeatureId} card candidates for action {key.ActionId}.");
			}
			return Task.CompletedTask;
		}

		var sentByHost = context.NetService switch
		{
			NetHostGameService host => context.SenderNetId == host.NetId,
			NetClientGameService client => context.SenderNetId == client.HostNetId,
			_ => false,
		};
		if (!sentByHost)
		{
			Entry.Log.Error(
				$"Rejected non-host {key.FeatureId} card-candidate broadcast from {context.SenderNetId}.");
			return Task.CompletedTask;
		}

		Accept(key, message.Candidates);
		return Task.CompletedTask;
	}

	private static TaskCompletionSource<IReadOnlyList<SerializableCard>> GetOrCreateWaiter(CardCandidateSyncKey key)
	{
		lock (Gate)
		{
			PruneExpiredEarlyMessages();
			if (Waiters.TryGetValue(key, out var existing))
				return existing;

			var waiter = new TaskCompletionSource<IReadOnlyList<SerializableCard>>(
				TaskCreationOptions.RunContinuationsAsynchronously);
			Waiters[key] = waiter;
			if (EarlyMessages.Remove(key, out var earlyMessage))
				waiter.TrySetResult(earlyMessage.Candidates);
			return waiter;
		}
	}

	private static void Accept(CardCandidateSyncKey key, IReadOnlyList<SerializableCard> candidates)
	{
		lock (Gate)
		{
			PruneExpiredEarlyMessages();
			if (Waiters.TryGetValue(key, out var waiter))
				waiter.TrySetResult(candidates);
			else
				EarlyMessages[key] = new EarlyMessage(candidates, Environment.TickCount64);
		}
	}

	private static IReadOnlyList<SerializableCard> CreateSnapshot(
		Func<IReadOnlyList<SerializableCard>> createCandidates)
	{
		var candidates = createCandidates()
			?? throw new InvalidOperationException("The card-candidate factory returned null.");
		if (candidates.Count > MaxCandidateCount)
		{
			throw new InvalidOperationException(
				$"Card-candidate list is too large to synchronize ({candidates.Count} candidates).");
		}

		return candidates.ToList();
	}

	private static void RemovePending(CardCandidateSyncKey key)
	{
		lock (Gate)
		{
			Waiters.Remove(key);
			EarlyMessages.Remove(key);
		}
	}

	private static void PruneExpiredEarlyMessages()
	{
		var oldestAllowed = Environment.TickCount64 - (long)SyncTimeout.TotalMilliseconds;
		foreach (var key in EarlyMessages
			         .Where(pair => pair.Value.ReceivedAt < oldestAllowed)
			         .Select(static pair => pair.Key)
			         .ToList())
		{
			EarlyMessages.Remove(key);
		}
	}

	private static void ValidateKey(CardCandidateSyncKey key)
	{
		if (string.IsNullOrWhiteSpace(key.FeatureId))
			throw new ArgumentException("FeatureId must not be empty.", nameof(key));
		if (System.Text.Encoding.UTF8.GetByteCount(key.FeatureId) > MaxFeatureIdBytes)
		{
			throw new ArgumentException(
				$"FeatureId must be at most {MaxFeatureIdBytes} UTF-8 bytes.",
				nameof(key));
		}
	}

	private static byte[] Serialize(CandidateMessage message)
	{
		ValidateKey(message.Key);
		if (message.Candidates.Count > MaxCandidateCount)
			throw new InvalidOperationException("Card-candidate list is too large to synchronize.");

		var writer = new PacketWriter { WarnOnGrow = false };
		writer.WriteInt((int)message.Authority, 8);
		writer.WriteString(message.Key.FeatureId);
		writer.WriteULong(message.Key.OwnerNetId);
		writer.WriteUInt(message.Key.ActionId);
		writer.WriteUInt(message.Key.SourceInstanceId);
		writer.WriteInt(message.Key.InvocationIndex);
		writer.WriteUInt((uint)message.Candidates.Count, 16);
		foreach (var candidate in message.Candidates)
			writer.Write(candidate);
		writer.ZeroByteRemainder();
		return [.. writer.Buffer.AsSpan(0, writer.BytePosition)];
	}

	private static CandidateMessage Deserialize(ReadOnlySpan<byte> bytes)
	{
		var reader = new PacketReader();
		reader.Reset([.. bytes]);
		var authority = (CardCandidateAuthority)reader.ReadInt(8);
		var featureId = reader.ReadString();
		var ownerNetId = reader.ReadULong();
		var actionId = reader.ReadUInt();
		var sourceInstanceId = reader.ReadUInt();
		var invocationIndex = reader.ReadInt();
		var count = (int)reader.ReadUInt(16);
		var candidates = new List<SerializableCard>(count);
		for (var index = 0; index < count; index++)
			candidates.Add(reader.Read<SerializableCard>());

		var key = new CardCandidateSyncKey(
			featureId,
			ownerNetId,
			actionId,
			sourceInstanceId,
			invocationIndex,
			default);
		ValidateKey(key);
		if (!Enum.IsDefined(authority))
			throw new InvalidOperationException($"Invalid card-candidate authority value {(int)authority}.");

		return new CandidateMessage(authority, key, candidates);
	}

	private sealed record CandidateMessage(
		CardCandidateAuthority Authority,
		CardCandidateSyncKey Key,
		IReadOnlyList<SerializableCard> Candidates);

	private sealed record EarlyMessage(
		IReadOnlyList<SerializableCard> Candidates,
		long ReceivedAt);
}
