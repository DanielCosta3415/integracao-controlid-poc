namespace Integracao.ControlID.PoC.Services.Push;

public static class PushCommandStatuses
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";
    public const string Queued = "queued";
    public const string Reserved = "reserved";
    public const string DeliveryUncertain = "delivery_uncertain";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Received = "received";

    // Historical ingress could set arbitrary statuses, but RawJson was empty or a JSON envelope.
    internal const string QueueOrigin = "push-queue:v2";
    internal const string ResultPrefix = QueueOrigin + "\n";
}
