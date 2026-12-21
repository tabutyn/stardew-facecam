using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FarmerFaceCam;

internal sealed class Presence
{
    public string Map { get; set; } = "";
    public bool Receiving { get; set; }
    public bool Holding { get; set; }
    // Stream changes on camera stop. Epoch survives that transition
    // so a viewer's own camera status can't interrupt someone else's video.
    public ulong Stream { get; set; }
    public ulong Epoch { get; set; }
}

// Identity comes from the authenticated Steam envelope and the host roster.
// Neither names nor farmer IDs supplied by a video packet are trusted.
internal static class Wire
{
    public const int ExpiryMs = 700;
    public const int HeartbeatMs = 2000;
    public const int MaxAgeMs = 5500;
    public const int Header = 24;
    private const uint Version = 0x31434642; // BFC1
    public static ulong Nonce() => BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) | 1;

    public static bool CanSend(Presence source, Presence target, bool sameMap, long age) =>
        sameMap && age >= 0 && age < MaxAgeMs && source.Epoch != 0 && target.Epoch != 0 &&
        source.Stream != 0 && target.Receiving && source.Map.Length > 0 && source.Map == target.Map;

    public static byte[] Pack(ulong sender, ulong receiver, uint sequence, byte[] payload)
    {
        var data = new byte[Header + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, Version);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(4), sender);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(12), receiver);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(20), sequence);
        payload.CopyTo(data, Header);
        return data;
    }

    public static bool Read(ReadOnlySpan<byte> data, ulong sender, ulong receiver, out uint sequence)
    {
        sequence = 0;
        if (data.Length < Header + 6 || data.Length > Header + Native.MaxPacket ||
            BinaryPrimitives.ReadUInt32LittleEndian(data) != Version ||
            BinaryPrimitives.ReadUInt64LittleEndian(data[4..]) != sender ||
            BinaryPrimitives.ReadUInt64LittleEndian(data[12..]) != receiver) return false;
        sequence = BinaryPrimitives.ReadUInt32LittleEndian(data[20..]);
        return sequence != 0;
    }
}
