namespace MediumPipeline;

public sealed class Stats
{
    public long Received { get; set; }
    public long ActiveIntake { get; set; }
    public long AdmittedToQueue { get; set; }
    public long Queued { get; set; }
    public long InFlight { get; set; }
    public long PendingBatch { get; set; }
    public long PendingBatchEvents { get; set; }
    public long Sending { get; set; }
    public long SendingEvents { get; set; }
    public long Invalid { get; set; }
    public long PayloadTooLarge { get; set; }
    public long Duplicate { get; set; }
    public long CapacityRejectedIntake { get; set; }
    public long CapacityRejectedQueue { get; set; }
    public long DrainRejected { get; set; }
    public long Batched { get; set; }
    public long SinkAcknowledged { get; set; }
    public long SinkFailed { get; set; }
    public long DrainDropped { get; set; }
    public Dictionary<string, long> LatencyHistogramMs { get; set; } = new()
    {
        ["10"] = 0, ["25"] = 0, ["50"] = 0, ["100"] = 0, ["250"] = 0,
        ["500"] = 0, ["1000"] = 0, ["2500"] = 0, ["5000"] = 0, ["overflow"] = 0
    };

    public Stats Copy()
    {
        var result = (Stats)MemberwiseClone();
        result.LatencyHistogramMs = new(LatencyHistogramMs);
        return result;
    }
}

public enum IntakeOutcome { Admitted, Invalid, TooLarge, IntakeFull, QueueFull, Draining }
internal enum TakeOutcome { Empty, Completed, Duplicate, Winner }
internal sealed record QueuedEvent(InputEvent Input, long EnqueuedAt);
internal sealed record ProcessedEvent(byte[] Record, long EnqueuedAt);
internal sealed record Batch(string Id, byte[] Payload, long[] EnqueuedAt)
{
    public int Count => EnqueuedAt.Length;
}
