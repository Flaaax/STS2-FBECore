using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace FBECore.Scripts.Multiplayer;

/// <summary>
/// 在原版可靠开局消息中附带最终黑名单策略，Sidecar 握手失败也能让全员一致降级。
/// 补丁放在消息总线，避免小型消息的序列化方法被内联；不修改 RitsuLib。
/// </summary>
internal static class ContentBlacklistRunDecision
{
	private const int Magic = 0x46424514;
	internal const int MaxPayloadBytes = 4 * 1024 * 1024;
	[ThreadStatic] private static ReceiveContext? _receiveContext;
	private sealed record ReceiveContext(NetClientGameService Client, ulong Sender);
	private static readonly AccessTools.FieldRef<NetMessageBus, PacketWriter> Writer =
		AccessTools.FieldRefAccess<NetMessageBus, PacketWriter>("_writer");
	private static readonly AccessTools.FieldRef<NetMessageBus, PacketReader> Reader =
		AccessTools.FieldRefAccess<NetMessageBus, PacketReader>("_reader");

	internal static void Register()
	{
		var harmony = new Harmony("FBECore.content_blacklist_run_decision");
		var serialize = AccessTools.DeclaredMethod(typeof(NetMessageBus), nameof(NetMessageBus.SerializeMessage));
		foreach (var type in new[] { typeof(LobbyBeginRunMessage), typeof(LobbyBeginLoadedRunMessage), typeof(ClientRejoinResponseMessage) })
		{
			var postfix = AccessTools.DeclaredMethod(typeof(ContentBlacklistRunDecision), nameof(Write)).MakeGenericMethod(type);
			harmony.Patch(serialize.MakeGenericMethod(type), postfix: new HarmonyMethod(postfix) { priority = Priority.First });
		}
		harmony.Patch(AccessTools.DeclaredMethod(typeof(NetMessageBus), nameof(NetMessageBus.TryDeserializeMessage)),
			postfix: new HarmonyMethod(typeof(ContentBlacklistRunDecision), nameof(Read)) { priority = Priority.First });
		harmony.Patch(AccessTools.DeclaredMethod(typeof(NetClientGameService), nameof(NetClientGameService.OnPacketReceived)),
			prefix: new HarmonyMethod(typeof(ContentBlacklistRunDecision), nameof(BeginReceive)),
			finalizer: new HarmonyMethod(typeof(ContentBlacklistRunDecision), nameof(EndReceive)));
	}

	// 重连响应到达时大厅尚未创建，必须从真实收包连接取得房主身份，不能依赖 Sidecar 会话。
	private static void BeginReceive(NetClientGameService __instance, ulong senderId, out ReceiveContext? __state)
	{
		__state = _receiveContext;
		_receiveContext = new ReceiveContext(__instance, senderId);
	}

	private static void EndReceive(ReceiveContext? __state) => _receiveContext = __state;

	private static void Write<T>(NetMessageBus __instance, T message, ref int length, ref byte[] __result)
		where T : INetMessage
	{
		var payload = ContentBlacklistMultiplayerSync.CaptureRunDecision();
		if (payload.Length > MaxPayloadBytes)
			throw new InvalidOperationException("Blacklist run decision exceeds maximum payload size.");
		var writer = Writer(__instance);
		// 补齐原版消息末尾的位，独立读入扩展时不改动原版及其他补丁使用的 reader。
		var padding = (8 - writer.BitPosition % 8) % 8;
		if (padding > 0)
			writer.WriteByte(0, padding);
		writer.WriteInt(Magic);
		writer.WriteInt(payload.Length);
		writer.WriteBytes(payload, payload.Length);
		length = (writer.BitPosition + 7) / 8;
		__result = writer.Buffer;
	}

	private static void Read(NetMessageBus __instance, byte[] packetBytes, bool __result, INetMessage? message, ulong? overrideSenderId)
	{
		if (!__result || message is not (LobbyBeginRunMessage or LobbyBeginLoadedRunMessage or ClientRejoinResponseMessage))
			return;
		var context = _receiveContext;
		if (context is null || !context.Client.IsConnected || context.Sender != context.Client.HostNetId ||
		    overrideSenderId != context.Client.HostNetId)
			return;
		var offset = (Reader(__instance).BitPosition + 7) / 8;
		if (packetBytes.Length - offset < 8)
			return;
		var reader = new PacketReader();
		reader.Reset(packetBytes.AsSpan(offset).ToArray());
		if (reader.ReadInt() != Magic)
			return;
		var length = reader.ReadInt();
		if (length < 0 || length > MaxPayloadBytes || length > reader.Buffer.Length - 8)
			throw new InvalidOperationException("Invalid blacklist run decision length.");
		var payload = new byte[length];
		reader.ReadBytes(payload, length);
		ContentBlacklistMultiplayerSync.ApplyRunDecision(payload, context.Client);
	}
}
