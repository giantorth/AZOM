using System;
using System.Collections.Generic;
using Azom.Protocol;

namespace Azom.Devices
{
    /// <summary>One unit's lane in a <see cref="PeripheralLaneRegistry{T}"/>.</summary>
    public interface IPeripheralLane : IDisposable
    {
        string Identity { get; }
        string PortName { get; }
        bool IsConnected { get; }
        /// <summary>Rides another device's pipe: no port of its own to enumerate,
        /// reopen or drop; its lifecycle follows the owning pipe.</summary>
        bool IsRouted { get; }
        bool TryConnect();
    }

    /// <summary>
    /// The lanes of one peripheral family — mBooster units, S12 units, standalone pedals /
    /// handbrakes / shifters / FCS. Each USB unit discovered by PID gets one, keyed by its
    /// USB instance id ("port:COMx" when the registry gave none); a routed lane rides
    /// another device's pipe and is added by its owner. A lock-free snapshot serves the
    /// hot paths. Ports open and close outside the lock: SerialPort.Open can block
    /// ~600 ms under Wine, and the telemetry and HID fan-outs take the lock every tick.
    /// </summary>
    public abstract class PeripheralLaneRegistry<T> : IDisposable where T : class, IPeripheralLane
    {
        protected readonly object Lock = new object();
        private readonly Dictionary<string, T> _byIdentity = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        private readonly List<T> _order = new List<T>();
        private volatile T[] _snapshot = Array.Empty<T>();
        private readonly Func<ushort, bool> _pidFilter;
        protected readonly string LogPrefix;

        protected PeripheralLaneRegistry(Func<ushort, bool> pidFilter, string logPrefix)
        {
            _pidFilter = pidFilter;
            LogPrefix = logPrefix;
        }

        /// <summary>Every lane, in the order they were added. Lock-free.</summary>
        public T[] Snapshot => _snapshot;

        public bool HasLanes => _snapshot.Length > 0;

        /// <summary>The lanes in order; hold <see cref="Lock"/>.</summary>
        protected List<T> OrderLocked => _order;

        /// <summary>Lanes by identity; hold <see cref="Lock"/>.</summary>
        protected Dictionary<string, T> ByIdentityLocked => _byIdentity;

        /// <summary>A lane for a newly enumerated unit, or null to skip the port this
        /// pass. Called under <see cref="Lock"/>: no I/O.</summary>
        protected abstract T? CreateUsbLane(string identity, MozaPortDiscovery.PortInfo port);

        /// <summary>Membership changed (under <see cref="Lock"/>, snapshot already rebuilt).</summary>
        protected virtual void OnLanesChangedLocked() { }

        /// <summary>A new USB lane, before its first connect (outside the lock).</summary>
        protected virtual void OnDiscovered(T lane) { }

        /// <summary>A USB lane whose unit is no longer enumerated, before its disposal
        /// (outside the lock).</summary>
        protected virtual void OnPortGone(T lane) { }

        /// <summary>A lane dropped and disposed, for any reason (outside the lock).</summary>
        protected virtual void OnRemoved(T lane) { }

        /// <summary>
        /// Walk the port-discovery cache for the family's PIDs: a lane for each new unit,
        /// connected after the lock; disposal for each USB unit no longer enumerated.
        /// Routed lanes are never dropped here.
        /// </summary>
        protected void SyncUsbLanes()
        {
            IReadOnlyList<MozaPortDiscovery.PortInfo> ports;
            try { ports = MozaPortDiscovery.Instance.EnumerateMatching(_pidFilter); }
            catch (Exception ex)
            {
                MozaLog.Debug($"{LogPrefix} Port enumeration failed: {ex.Message}");
                return;
            }

            var present = new Dictionary<string, MozaPortDiscovery.PortInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in ports)
            {
                if (string.IsNullOrEmpty(p.PortName)) continue;
                present[!string.IsNullOrEmpty(p.InstanceId) ? p.InstanceId : "port:" + p.PortName] = p;
            }

            List<T>? added = null, removed = null;
            lock (Lock)
            {
                foreach (var kvp in present)
                {
                    if (_byIdentity.ContainsKey(kvp.Key)) continue;
                    var lane = CreateUsbLane(kvp.Key, kvp.Value);
                    if (lane == null) continue;
                    _byIdentity[kvp.Key] = lane;
                    _order.Add(lane);
                    (added ??= new List<T>()).Add(lane);
                }
                foreach (var lane in _order)
                    if (!lane.IsRouted && !present.ContainsKey(lane.Identity))
                        (removed ??= new List<T>()).Add(lane);
                if (removed != null)
                    foreach (var lane in removed) RemoveLocked(lane);
                if (added != null || removed != null) PublishLocked();
            }

            if (added != null)
                foreach (var lane in added)
                {
                    OnDiscovered(lane);
                    try
                    {
                        if (!lane.TryConnect())
                            MozaLog.Debug($"{LogPrefix} {lane.PortName} did not open — retrying next tick");
                    }
                    catch (Exception ex) { MozaLog.Warn($"{LogPrefix} Connect failed for {lane.Identity}: {ex.Message}"); }
                }
            if (removed != null)
                foreach (var lane in removed)
                {
                    OnPortGone(lane);
                    DisposeRemoved(lane);
                }
        }

        /// <summary>Reopen USB lanes whose port dropped; a routed lane waits for its
        /// owner's pipe.</summary>
        protected void ReconnectDropped()
        {
            foreach (var lane in _snapshot)
            {
                if (lane.IsConnected || lane.IsRouted) continue;
                try { lane.TryConnect(); }
                catch (Exception ex) { MozaLog.Debug($"{LogPrefix} Reconnect: {ex.Message}"); }
            }
        }

        /// <summary>Register a lane built elsewhere (a routed one). False when the identity
        /// is taken. Under <see cref="Lock"/>, held by the caller.</summary>
        protected bool AddLocked(T lane)
        {
            if (_byIdentity.ContainsKey(lane.Identity)) return false;
            _byIdentity[lane.Identity] = lane;
            _order.Add(lane);
            PublishLocked();
            return true;
        }

        /// <summary>Drop a lane from the registry without disposing it. Under
        /// <see cref="Lock"/>, held by the caller.</summary>
        protected void RemoveLocked(T lane)
        {
            _byIdentity.Remove(lane.Identity);
            _order.Remove(lane);
        }

        /// <summary>Rebuild the snapshot after an add/remove made under <see cref="Lock"/>.</summary>
        protected void PublishLocked()
        {
            _snapshot = _order.ToArray();
            OnLanesChangedLocked();
        }

        /// <summary>Dispose and drop the lanes <paramref name="which"/> selects.</summary>
        protected void DropLanes(Func<T, bool> which)
        {
            List<T> dropped;
            lock (Lock)
            {
                dropped = _order.FindAll(l => which(l));
                if (dropped.Count == 0) return;
                foreach (var lane in dropped) RemoveLocked(lane);
                PublishLocked();
            }
            foreach (var lane in dropped) DisposeRemoved(lane);
        }

        private void DisposeRemoved(T lane)
        {
            try { lane.Dispose(); }
            catch (Exception ex) { MozaLog.Debug($"{LogPrefix} Dispose {lane.Identity}: {ex.Message}"); }
            OnRemoved(lane);
        }

        /// <summary>USB lanes only; routed lanes follow their owner.</summary>
        public void ReleaseUsbLanes() => DropLanes(l => !l.IsRouted);

        public virtual void Dispose() => DropLanes(_ => true);
    }
}
