using System;
using System.Collections.Generic;
using System.Diagnostics;
using Azom.Protocol;

namespace Azom.Devices.MBooster
{
    // One lane can have several units answering the same role selector.
    // Keep source and role together so a host's zero cannot replace a remote sample.
    internal sealed class MBoosterPedalTheta
    {
        internal const string Throttle = "mbooster-throttle-output";
        internal const string Brake = "mbooster-brake-output";
        private readonly Dictionary<(byte, MBoosterRole), (int Raw, long Ticks)> _samples =
            new Dictionary<(byte, MBoosterRole), (int, long)>();

        internal static string? Command(MBoosterRole role) =>
            role == MBoosterRole.Throttle ? Throttle : role == MBoosterRole.Brake ? Brake : null;

        internal void Store(in ParsedResponse reply)
        {
            if (reply.PayloadLength != 2 || reply.IsWriteEcho) return;
            var role = reply.Name == Throttle ? MBoosterRole.Throttle :
                reply.Name == Brake ? MBoosterRole.Brake : MBoosterRole.Disabled;
            if (role == MBoosterRole.Disabled) return;
            lock (_samples) _samples[(reply.DeviceId, role)] = (reply.IntValue, Stopwatch.GetTimestamp());
        }

        internal int Read(byte device, MBoosterRole role, TimeSpan maxAge)
        {
            lock (_samples)
            {
                if (!_samples.TryGetValue((device, role), out var sample)) return -1;
                long age = Stopwatch.GetTimestamp() - sample.Ticks;
                return age <= maxAge.TotalSeconds * Stopwatch.Frequency ? sample.Raw : -1;
            }
        }

        internal void Clear() { lock (_samples) _samples.Clear(); }
    }
}
