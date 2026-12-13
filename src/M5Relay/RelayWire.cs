using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace BetterConnection.M5Relay;

internal enum Role : byte { Host = 1, Guest = 2 }
internal enum FrameKind : byte { Hello = 1, Uplink = 2, Ready = 3, Downlink = 4, Challenge = 5, Confirm = 6, Probe = 7, Pong = 8 }

internal readonly record struct Header(FrameKind Kind, Role Role, Guid Room, ulong Sequence);

internal static class RelayWire
{
    private const uint Magic = 0x42435201;
    private const int HeaderSize = 30;
    private const int TagSize = 16;
    public const int KeySize = 32;
    public const int CookieSize = 16;
    public const int ProbeSize = sizeof(ulong);
    public const int PayloadLimit = 2048;

    public static byte[] Encode(Header header, ReadOnlySpan<byte> key, ReadOnlySpan<byte> payload = default)
    {
        var bytes = new byte[HeaderSize + payload.Length + TagSize];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, Magic);
        bytes[4] = (byte)header.Kind;
        bytes[5] = (byte)header.Role;
        header.Room.TryWriteBytes(bytes.AsSpan(6, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(22, 8), header.Sequence);
        payload.CopyTo(bytes.AsSpan(HeaderSize));
        Span<byte> tag = stackalloc byte[32];
        HMACSHA256.HashData(key, bytes.AsSpan(0, bytes.Length - TagSize), tag);
        tag[..TagSize].CopyTo(bytes.AsSpan(bytes.Length - TagSize));
        return bytes;
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> bytes, out Header header)
    {
        header = default;
        if (bytes.Length < HeaderSize + TagSize || bytes.Length > HeaderSize + TagSize + PayloadLimit ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes) != Magic) return false;

        var kind = (FrameKind)bytes[4];
        var role = (Role)bytes[5];
        int size = bytes.Length - HeaderSize - TagSize;
        if (role is not (Role.Host or Role.Guest)) return false;
        if (kind is FrameKind.Hello or FrameKind.Challenge or FrameKind.Confirm)
        {
            if (size != CookieSize) return false;
        }
        else if (kind == FrameKind.Pong)
        {
            if (size != ProbeSize) return false;
        }
        else if (kind is FrameKind.Ready or FrameKind.Probe)
        {
            if (size != 0) return false;
        }
        else if (kind is not (FrameKind.Uplink or FrameKind.Downlink) || size == 0) return false;

        ulong sequence = BinaryPrimitives.ReadUInt64BigEndian(bytes[22..]);
        if (sequence == 0) return false;
        header = new Header(kind, role, new Guid(bytes.Slice(6, 16), bigEndian: true), sequence);
        return true;
    }

    public static bool Verify(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> key)
    {
        Span<byte> tag = stackalloc byte[32];
        HMACSHA256.HashData(key, bytes[..^TagSize], tag);
        return CryptographicOperations.FixedTimeEquals(tag[..TagSize], bytes[^TagSize..]);
    }

    public static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> bytes) => bytes[HeaderSize..^TagSize];
}

internal sealed class SequenceWindow
{
    private ulong _latest;
    private ulong _seen;

    public bool Accept(ulong sequence)
    {
        if (sequence > _latest)
        {
            ulong distance = sequence - _latest;
            _seen = distance >= 64 ? 1 : (_seen << (int)distance) | 1;
            _latest = sequence;
            return true;
        }

        ulong behind = _latest - sequence;
        if (behind >= 64) return false;
        ulong flag = 1UL << (int)behind;
        if ((_seen & flag) != 0) return false;
        _seen |= flag;
        return true;
    }
}

internal static class UdpErrors
{
    public static bool IsTransient(SocketException ex) => ex.SocketErrorCode is
        SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.NetworkReset or SocketError.HostUnreachable or
        SocketError.NetworkUnreachable or SocketError.MessageSize or SocketError.NoBufferSpaceAvailable;
}
