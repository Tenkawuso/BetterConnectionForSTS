using System;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BetterConnection.GameAdapter.Diagnostics;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;

namespace BetterConnection.GameAdapter.Wire
{
    /// <summary>
    /// Custom sideband framing over the reliable NetHost/NetClient transport.
    /// Packets start with magic [0xBC, 0x4D, 0x30] and are intercepted in OnPacketReceived Prefixes
    /// before vanilla NetMessageBus runs.
    /// </summary>
    internal static class M0SidebandChannel
    {
        private const byte Magic0 = 0xBC;
        private const byte Magic1 = 0x4D; // 'M'
        private const byte Magic2 = 0x30; // '0'
        private const int HeaderSize = 8;

        private static readonly ConcurrentQueue<(ulong SenderId, M0SidebandKind Kind, string Json, NetClientGameService? Receiver)> InboundQueue = new();

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public static byte[] Encode<T>(M0SidebandKind kind, T payload)
        {
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] packet = new byte[HeaderSize + body.Length];
            packet[0] = Magic0;
            packet[1] = Magic1;
            packet[2] = Magic2;
            packet[3] = (byte)kind;
            BitConverter.TryWriteBytes(packet.AsSpan(4, 4), body.Length);
            Buffer.BlockCopy(body, 0, packet, HeaderSize, body.Length);
            return packet;
        }

        public static bool TryDecode(byte[]? bytes, out M0SidebandKind kind, out string json)
        {
            kind = default;
            json = string.Empty;

            if (bytes == null || bytes.Length < HeaderSize)
            {
                return false;
            }

            if (bytes[0] != Magic0 || bytes[1] != Magic1 || bytes[2] != Magic2)
            {
                return false;
            }

            int payloadLength = BitConverter.ToInt32(bytes, 4);
            if (payloadLength < 0 || payloadLength > bytes.Length - HeaderSize)
            {
                return false;
            }

            kind = (M0SidebandKind)bytes[3];
            json = Encoding.UTF8.GetString(bytes, HeaderSize, payloadLength);
            return true;
        }

        public static T? DeserializePayload<T>(string json) =>
            JsonSerializer.Deserialize<T>(json, JsonOptions);

        public static bool SendToClient<T>(
            NetHostGameService? hostService,
            ulong peerId,
            M0SidebandKind kind,
            T payload,
            int channel = 0)
        {
            if (hostService?.NetHost == null || !hostService.IsConnected)
            {
                return false;
            }

            byte[] packet = Encode(kind, payload);
            hostService.NetHost.SendMessageToClient(peerId, packet, packet.Length, NetTransferMode.Reliable, channel);
            M0LiveDiagnostics.WriteLine($"Sideband.SendToClient kind={kind} peerId={peerId} bytes={packet.Length}");
            return true;
        }

        public static bool SendToHost<T>(
            NetClientGameService? clientService,
            M0SidebandKind kind,
            T payload,
            int channel = 0)
        {
            if (clientService?.NetClient == null || !clientService.IsConnected)
            {
                return false;
            }

            byte[] packet = Encode(kind, payload);
            clientService.NetClient.SendMessageToHost(packet, packet.Length, NetTransferMode.Reliable, channel);
            M0LiveDiagnostics.WriteLine($"Sideband.SendToHost kind={kind} netId={clientService.NetId} bytes={packet.Length}");
            return true;
        }

        public static bool TryHandleIncomingPacket(ulong senderId, byte[]? packetBytes, NetClientGameService? receiver = null)
        {
            if (!TryDecode(packetBytes, out var kind, out var json))
            {
                return false;
            }

            InboundQueue.Enqueue((senderId, kind, json, receiver));
            M0LiveDiagnostics.WriteLine($"Sideband.Recv kind={kind} senderId={senderId} len={json.Length}");
            return true;
        }

        public static bool TryDequeueInbound(out ulong senderId, out M0SidebandKind kind, out string json, out NetClientGameService? receiver)
        {
            if (InboundQueue.TryDequeue(out var item))
            {
                senderId = item.SenderId;
                kind = item.Kind;
                json = item.Json;
                receiver = item.Receiver;
                return true;
            }

            senderId = 0;
            kind = default;
            json = string.Empty;
            receiver = null;
            return false;
        }
    }
}
