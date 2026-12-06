using System.Buffers.Binary;
using System.Numerics;

namespace AvatarStar.Server.Game;

internal sealed class PlacedProfessionDevice(Vector3 castPosition, long placedAt)
{
    private readonly object _gate = new();
    private Vector3? _reportedPosition;

    internal Vector3 Position
    {
        get { lock (_gate) return _reportedPosition ?? castPosition; }
    }

    internal bool TryReport(ReadOnlySpan<byte> payload, long now)
    {
        // C->S 151 carries the actual device landing after C->S 152 reports the throw origin.
        if (now < placedAt || now - placedAt > 5000 || payload.Length != 11 || payload[0] != 1) return false;
        var position = new Vector3(BinaryPrimitives.ReadInt16LittleEndian(payload[1..]),
            BinaryPrimitives.ReadInt16LittleEndian(payload[3..]), BinaryPrimitives.ReadInt16LittleEndian(payload[5..])) / 256f;
        lock (_gate)
        {
            if (_reportedPosition.HasValue) return false;
            _reportedPosition = position;
            return true;
        }
    }
}
