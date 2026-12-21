namespace Azom.Telemetry.Sessions
{
    /// <summary>
    /// One outbound session's seq counter: <see cref="Next"/> is the next seq to send.
    /// Hold <see cref="Lock"/> across the whole read-chunk-send-write of a train: two
    /// writers that read the same seq each emit their frames and the slower one writes
    /// back a lower value, and the wheel keys retransmit suppression on the literal seq,
    /// so it drops the repeats as duplicates and the message stays stuck.
    /// </summary>
    internal sealed class SessionSeqCounter
    {
        public readonly object Lock = new object();

        /// <summary>Next seq to send. Read and write under <see cref="Lock"/>.</summary>
        public int Next;

        public void Set(int next)
        {
            lock (Lock) Next = next;
        }
    }
}
