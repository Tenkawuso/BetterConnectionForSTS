using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace BetterConnection.GameAdapter.Hydration;

internal static class RecoveryPacket
{
    public static string Write(Action<PacketWriter> serialize)
    {
        var writer = new PacketWriter();
        serialize(writer);
        writer.ZeroByteRemainder();
        return Convert.ToBase64String(writer.Buffer, 0, writer.BytePosition);
    }

    public static PacketReader Read(string data)
    {
        var reader = new PacketReader();
        reader.Reset(Convert.FromBase64String(data));
        return reader;
    }

    public static string Hash(byte[] data)
    {
        using var hashing = new Godot.HashingContext();
        hashing.Start(Godot.HashingContext.HashType.Sha256);
        hashing.Update(data);
        return Convert.ToHexString(hashing.Finish());
    }

    public static void PushRoom(RunManager manager, RunState state, AbstractRoom room, int? roomId, int nextRoomId)
    {
        AccessTools.PropertySetter(typeof(AbstractRoom), "Id").Invoke(room, new object?[] { roomId });
        AccessTools.PropertySetter(typeof(RunState), nameof(RunState.NextRoomId)).Invoke(state, new object[] { nextRoomId });
        state.PushRoom(room);
        AccessTools.Method(typeof(RunManager), "AfterMapLocationChanged").Invoke(manager, null);
    }
}
