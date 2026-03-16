// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Rdp.Simple.Plugin.Protocol;

/// <summary>
/// Simple ping message structure .
/// 
/// Wire format (little-endian):
/// - sequenceNumber: uint32 (4 bytes)
/// - utcTicks: int64 (8 bytes)  
/// - payload: variable length byte array
/// </summary>
public class PingMessage
{
    /// <summary>
    /// Sequence number for tracking ping/pong pairs.
    /// </summary>
    public uint SequenceNumber { get; set; }

    /// <summary>
    /// UTC timestamp in 100-nanosecond ticks (DateTime.UtcNow.Ticks).
    /// Used to calculate round-trip time.
    /// </summary>
    public long UtcTicks { get; set; }

    /// <summary>
    /// Payload data (deterministic pattern for testing).
    /// </summary>
    public byte[] Payload { get; set; } = Array.Empty<byte>();

    /// <summary>
    /// Creates a new PingMessage with default values.
    /// </summary>
    public PingMessage() { }

    /// <summary>
    /// Creates a new PingMessage with the specified values.
    /// </summary>
    public PingMessage(uint sequenceNumber, long utcTicks, byte[]? payload = null)
    {
        SequenceNumber = sequenceNumber;
        UtcTicks = utcTicks;
        Payload = payload ?? Array.Empty<byte>();
    }

    /// <summary>
    /// Human-readable string for logging.
    /// </summary>
    public override string ToString()
    {
        return $"PingMessage[Seq={SequenceNumber}, Ticks={UtcTicks}, PayloadSize={Payload.Length}]";
    }
}
