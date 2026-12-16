using System;
using System.Collections.Generic;

namespace Azom.Hardware
{
    /// <summary>What a device readback means for one cached setting.</summary>
    internal enum CfgPrimeAction
    {
        /// <summary>First value seen for the key; adopted.</summary>
        Adopted,
        /// <summary>Device matches the cache.</summary>
        Converged,
        /// <summary>Not trusted yet (our write is still in flight, or the device isn't
        /// identified); re-read after <see cref="CfgPrime.VerifyInMs"/>.</summary>
        Verify,
        /// <summary>Contradiction adopted; nothing to re-assert (it is what was intended,
        /// nothing was, or the device never identified itself).</summary>
        Overridden,
        /// <summary>Contradiction adopted; write <see cref="CfgPrime.Desired"/> again.</summary>
        Reassert,
        /// <summary>Contradiction adopted with the re-assert budget spent: the device
        /// won't hold <see cref="CfgPrime.Desired"/>.</summary>
        Refused,
    }

    internal readonly struct CfgPrime
    {
        public readonly CfgPrimeAction Action;
        /// <summary>Last intended value, when one was recorded.</summary>
        public readonly long? Desired;
        public readonly double VerifyInMs;

        public CfgPrime(CfgPrimeAction action, long? desired = null, double verifyInMs = -1)
        {
            Action = action;
            Desired = desired;
            VerifyInMs = verifyInMs;
        }
    }

    /// <summary>
    /// Write-on-change cache for one device's flash-backed settings, with the
    /// device's own readback as ground truth. Per key it holds:
    ///  · the value last written (the change gate),
    ///  · the value last intended, recorded even when the gate suppressed the write,
    ///    so a contradicting readback can be re-asserted,
    ///  · when it was last written, so a contradicting readback can tell "the device
    ///    really diverged" from "our write is still in flight",
    ///  · a bounded re-assert count, so a register the device refuses can't turn
    ///    repeated readbacks into an endless flash-write loop.
    /// Keyed by the device's identity bytes (the base's MCU UID; the wheel's settled
    /// WheelIdentity key): only a change between two known identities clears it.
    /// No I/O inside the lock. Caches built on a shared lock may be held by the caller
    /// across an enqueue-only send, so they record writes in wire order.
    /// </summary>
    internal sealed class DeviceCfgCache
    {
        internal const double AdoptQuietMs = 1500.0;
        internal const double VerifySlackMs = 250.0;
        // Re-reads granted per key while the device is unidentified; one normally
        // spans the identity probe, the second covers a retried one.
        private const int MaxIdentityWaits = 2;

        private readonly Dictionary<string, long> _cache = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _lastWriteTicks = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _desired = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _reassertCount = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _identityWaits = new Dictionary<string, int>(StringComparer.Ordinal);
        private byte[] _uid = Array.Empty<byte>();
        private readonly object _lock;
        private readonly int _maxReasserts;
        private readonly bool _awaitIdentity;

        /// <param name="awaitIdentity">Hold off a re-assert while the device is
        /// unidentified but the cache belongs to a known one: its readbacks can arrive
        /// before its UID, and a different device must not get this one's values.</param>
        internal DeviceCfgCache(int maxReasserts, bool awaitIdentity = false, object? sharedLock = null)
        {
            _maxReasserts = maxReasserts;
            _awaitIdentity = awaitIdentity;
            _lock = sharedLock ?? new object();
        }

        internal void SyncUid(byte[]? uid)
        {
            lock (_lock) SyncUidLocked(uid);
        }

        // An unknown UID is not evidence of a different device: it arrives
        // asynchronously, is blanked on every reconnect, and some devices never
        // report one. Adopt the first known UID; clear only on a different known one.
        private void SyncUidLocked(byte[]? uid)
        {
            if (uid == null || uid.Length == 0) return;
            if (_identityWaits.Count != 0) _identityWaits.Clear();
            if (_uid.Length == 0) { _uid = (byte[])uid.Clone(); return; }

            bool same = uid.Length == _uid.Length;
            for (int i = 0; same && i < uid.Length; i++)
                if (uid[i] != _uid[i]) same = false;
            if (same) return;

            _cache.Clear();
            _lastWriteTicks.Clear();
            _desired.Clear();
            _reassertCount.Clear();
            _uid = (byte[])uid.Clone();
        }

        /// <summary>True (and records the write) iff <paramref name="value"/> differs
        /// from the last value written. Records the intent either way.</summary>
        internal bool Changed(string key, long value)
        {
            lock (_lock)
            {
                _desired[key] = value;
                if (_cache.TryGetValue(key, out var prev) && prev == value) return false;
                _cache[key] = value;
                _lastWriteTicks[key] = DateTime.UtcNow.Ticks;
                return true;
            }
        }

        /// <summary>Peek the change gate without recording.</summary>
        internal bool Differs(string key, long value)
        {
            lock (_lock)
                return !(_cache.TryGetValue(key, out var prev) && prev == value);
        }

        /// <summary>The cached value for <paramref name="key"/>, if any.</summary>
        internal bool Holds(string key, out long value)
        {
            lock (_lock)
                return _cache.TryGetValue(key, out value);
        }

        /// <summary>Record a write that already went out (ungated writers).</summary>
        internal void NoteWrite(string key, long value)
        {
            lock (_lock)
            {
                _cache[key] = value;
                _desired[key] = value;
                _lastWriteTicks[key] = DateTime.UtcNow.Ticks;
            }
        }

        /// <summary>The re-assert <see cref="Prime"/> handed back never went out: hold
        /// the intent again and refund the attempt, so the next readback re-asserts.</summary>
        internal void ReassertDropped(string key, long value)
        {
            lock (_lock)
            {
                _cache[key] = value;
                if (_reassertCount.TryGetValue(key, out int tries))
                {
                    if (tries <= 1) _reassertCount.Remove(key);
                    else _reassertCount[key] = tries - 1;
                }
            }
        }

        /// <summary>The device went away: a re-assert whose verify read it cut off never
        /// settled, so every key gets its allowance back.</summary>
        internal void ResetBudgets()
        {
            lock (_lock)
            {
                _reassertCount.Clear();
                _identityWaits.Clear();
            }
        }

        internal (long? Cached, long? Desired) Diag(string key)
        {
            lock (_lock)
            {
                long? cached = _cache.TryGetValue(key, out var c) ? c : (long?)null;
                long? desired = _desired.TryGetValue(key, out var d) ? d : (long?)null;
                return (cached, desired);
            }
        }

        internal void Forget(string key)
        {
            lock (_lock) ForgetLocked(key);
        }

        internal void ForgetWhere(Func<string, bool> match)
        {
            lock (_lock)
            {
                List<string>? keys = null;
                foreach (var k in _cache.Keys)
                    if (match(k)) (keys ??= new List<string>()).Add(k);
                foreach (var k in _desired.Keys)
                    if (match(k) && !_cache.ContainsKey(k)) (keys ??= new List<string>()).Add(k);
                if (keys != null)
                    foreach (var k in keys) ForgetLocked(k);
            }
        }

        private void ForgetLocked(string key)
        {
            _cache.Remove(key);
            _lastWriteTicks.Remove(key);
            _desired.Remove(key);
            _reassertCount.Remove(key);
            _identityWaits.Remove(key);
        }

        /// <summary>
        /// Fold a value the device itself reported into the cache. A contradiction
        /// outside the quiet window is adopted (the gate must reflect what the device
        /// holds) and the intended value is handed back for one bounded re-assert.
        /// </summary>
        internal CfgPrime Prime(string key, long deviceValue, byte[]? uid)
        {
            lock (_lock)
            {
                SyncUidLocked(uid);
                long? desired = _desired.TryGetValue(key, out var d) ? d : (long?)null;
                if (!_cache.TryGetValue(key, out var cached))
                {
                    _cache[key] = deviceValue;
                    return new CfgPrime(CfgPrimeAction.Adopted, desired);
                }
                if (cached == deviceValue)
                {
                    // Converged — a genuinely new divergence later gets its full allowance.
                    _reassertCount.Remove(key);
                    return new CfgPrime(CfgPrimeAction.Converged, desired);
                }

                double sinceMs = _lastWriteTicks.TryGetValue(key, out var lastWrite)
                    ? (DateTime.UtcNow.Ticks - lastWrite) / (double)TimeSpan.TicksPerMillisecond
                    : double.MaxValue;
                if (sinceMs < AdoptQuietMs)
                    return new CfgPrime(CfgPrimeAction.Verify, desired, AdoptQuietMs - sinceMs + VerifySlackMs);

                if (_awaitIdentity && (uid == null || uid.Length == 0) && _uid.Length != 0)
                {
                    _identityWaits.TryGetValue(key, out int waits);
                    if (waits < MaxIdentityWaits)
                    {
                        _identityWaits[key] = waits + 1;
                        return new CfgPrime(CfgPrimeAction.Verify, desired, AdoptQuietMs + VerifySlackMs);
                    }
                    // Still unidentified: take the device's value, write nothing to it.
                    _cache[key] = deviceValue;
                    return new CfgPrime(CfgPrimeAction.Overridden, desired);
                }

                _cache[key] = deviceValue;
                if (!desired.HasValue || desired.Value == deviceValue)
                    return new CfgPrime(CfgPrimeAction.Overridden, desired);
                _reassertCount.TryGetValue(key, out int tries);
                if (tries >= _maxReasserts)
                    return new CfgPrime(CfgPrimeAction.Refused, desired);
                _reassertCount[key] = tries + 1;
                return new CfgPrime(CfgPrimeAction.Reassert, desired);
            }
        }
    }
}
