using System.Buffers.Binary;
using System.Numerics;

namespace AvatarStar.Server.Game;

internal sealed class PlacedProfessionDevice(byte id, Vector3 castPosition, long placedAt)
{
    private const int ReportWindowMs = 5000;
    private readonly object _gate = new();
    private readonly TaskCompletionSource _landing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal byte Id { get; } = id;
    private Vector3? _reportedPosition;

    internal Vector3 Position
    {
        get { lock (_gate) return _reportedPosition ?? castPosition; }
    }

    internal bool IsReportExpired(long now) => now - placedAt > ReportWindowMs;

    internal async Task WaitForLandingAsync(CancellationToken cancellationToken = default)
    {
        var remaining = placedAt + ReportWindowMs - Environment.TickCount64;
        if (remaining <= 0) return;
        try
        {
            await _landing.Task.WaitAsync(TimeSpan.FromMilliseconds(remaining), cancellationToken);
        }
        catch (TimeoutException)
        {
            // Older clients can omit the landing report, so use the cast position as a fallback.
        }
    }

    internal bool TryReport(ReadOnlySpan<byte> payload, long now)
    {
        // C->S 151 carries the actual device landing after C->S 152 reports the throw origin.
        // Its first byte is the runtime device ID from SC185 (9511 #23433, #26487).
        if (now < placedAt || IsReportExpired(now) || payload.Length != 11 || payload[0] != Id) return false;
        var position = new Vector3(BinaryPrimitives.ReadInt16LittleEndian(payload[1..]),
            BinaryPrimitives.ReadInt16LittleEndian(payload[3..]), BinaryPrimitives.ReadInt16LittleEndian(payload[5..])) / 256f;
        lock (_gate)
        {
            if (_reportedPosition.HasValue) return false;
            _reportedPosition = position;
        }
        _landing.TrySetResult();
        return true;
    }
}
