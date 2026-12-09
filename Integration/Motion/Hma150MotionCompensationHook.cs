using System;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using MozaPlugin.Diagnostics;
using SimHub.Plugins.Motion.Geometry;
using Simhub.Plugins.Motion.Settings;

namespace MozaPlugin.Integration.Motion
{
    /// <summary>
    /// Puts the HMA150's pivot and driven pose (<see cref="Hma150MotionCompensation"/>) into a geometry
    /// result on SimHub's motion thread, right before SimHub's VR motion compensation reads it.
    ///
    /// The output itself cannot do this. <c>MotionDevice.Update</c> builds a new result every tick, hands it
    /// to the outputs and calls the MC on it straight away, but every output runs on its own
    /// <c>OutputWorker</c> thread. Since SimHub 9.13.6 that worker is woken by the hand-over itself
    /// ("Synchronize motion controllers", on by default), so writes from <c>UpdateInternal</c> raced the
    /// MC's reads of the same result: the MC got SimHub's pose or the driven one, the seat pivot or the
    /// rig's, frame by frame, and the headset view jumped.
    ///
    /// So the device's MC entries (<c>MotionDevice.MotionCompensations</c>, private; one element in 9.13.11,
    /// <c>OpenXRMC</c>) are wrapped. Their interface, <c>IMotionCompensation</c>, is internal to SimHub, so
    /// the wrapper is generated at run time (<see cref="InterfaceProxyBuilder"/>): every member forwards to
    /// SimHub's MC, and <c>Update</c> runs <see cref="Hma150MotionCompensationGate.Before"/> first and
    /// <see cref="Hma150MotionCompensationGate.After"/> in a finally. SimHub's UI reaches the MC through
    /// <c>MotionDevice.OpenXRMC</c>, not this array, so it keeps the original object. Anything missing on a
    /// later SimHub (the field, the proxy) is logged once and the HMA150 values are then not applied, which
    /// leaves the MC on SimHub's pose and the seat pivot, steady.
    /// See docs/simhub.md § Motion compensation with the HMA150.
    /// </summary>
    internal static class Hma150MotionCompensationHook
    {
        /// <summary>The private <c>IMotionCompensation[]</c> on <c>MotionDevice</c> that its Update and transitions call.</summary>
        internal const string CompensationsField = "MotionCompensations";

        /// <summary>The interface method the gate runs around; it takes the <see cref="CompositeGeometryResult"/>.</summary>
        internal const string UpdateMethod = "Update";

        private static readonly object s_lock = new object();
        private static readonly ConditionalWeakTable<object, Hma150MotionCompensationGate> s_gates =
            new ConditionalWeakTable<object, Hma150MotionCompensationGate>();
        private static FieldInfo? s_field;
        private static Type? s_proxyType;
        private static bool s_lookedUp, s_proxyFailed, s_warned;

        /// <summary>
        /// Wrap every MC entry of <paramref name="device"/> for <paramref name="owner"/>. An entry already
        /// wrapped for another output instance (SimHub rebuilt the output) is re-wrapped for this one.
        /// False when it cannot be done on this SimHub version.
        /// </summary>
        public static bool Attach(MotionDevice device, MozaHma150Output owner)
        {
            lock (s_lock)
            {
                var entries = Entries(device);
                var proxyType = entries == null ? null : ProxyType(entries.GetType().GetElementType()!);
                if (entries == null || proxyType == null) return false;
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries.GetValue(i);
                    if (entry == null) continue;
                    if (s_gates.TryGetValue(entry, out var wrapped))
                    {
                        if (ReferenceEquals(wrapped.Owner, owner)) continue;
                        entry = wrapped.Inner;
                    }
                    var gate = new Hma150MotionCompensationGate(entry, owner);
                    var proxy = Activator.CreateInstance(proxyType, entry, gate)!;
                    s_gates.Add(proxy, gate);
                    entries.SetValue(proxy, i);
                }
                return true;
            }
        }

        /// <summary>Put back the entries <paramref name="owner"/> wrapped.</summary>
        public static void Detach(MotionDevice? device, MozaHma150Output owner)
        {
            if (device == null) return;
            lock (s_lock)
            {
                var entries = Entries(device);
                if (entries == null) return;
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries.GetValue(i);
                    if (entry != null && s_gates.TryGetValue(entry, out var gate) && ReferenceEquals(gate.Owner, owner))
                        entries.SetValue(gate.Inner, i);
                }
            }
        }

        // Under s_lock.
        private static Array? Entries(MotionDevice device)
        {
            if (!s_lookedUp)
            {
                s_lookedUp = true;
                var field = typeof(MotionDevice).GetField(CompensationsField, BindingFlags.NonPublic | BindingFlags.Instance);
                s_field = field != null && field.FieldType.IsArray && field.FieldType.GetElementType()!.IsInterface ? field : null;
            }
            var entries = s_field?.GetValue(device) as Array;
            if (entries == null) WarnOnce($"this SimHub version has no MotionDevice.{CompensationsField} array");
            return entries;
        }

        // Under s_lock.
        private static Type? ProxyType(Type compensation)
        {
            if (s_proxyType != null || s_proxyFailed) return s_proxyType;
            try
            {
                s_proxyType = InterfaceProxyBuilder.Build(compensation, typeof(Hma150MotionCompensationGate),
                    MethodOf((g, r) => g.Before(r)), MethodOf((g, r) => g.After(r)),
                    typeof(CompositeGeometryResult), UpdateMethod);
            }
            catch (Exception ex)
            {
                s_proxyFailed = true;
                WarnOnce($"its motion compensation could not be wrapped ({ex.GetType().Name}: {ex.Message})");
            }
            return s_proxyType;
        }

        private static MethodInfo MethodOf(Expression<Action<Hma150MotionCompensationGate, CompositeGeometryResult>> call)
            => ((MethodCallExpression)call.Body).Method;

        private static void WarnOnce(string why)
        {
            if (s_warned) return;
            s_warned = true;
            MozaLog.Warn($"[AZOM/Motion] VR motion compensation: {why}; the HMA150 pivot and driven pose are not applied");
        }
    }

    /// <summary>
    /// What the generated MC wrapper calls around SimHub's <c>IMotionCompensation.Update</c>, on the motion
    /// thread. Public because the generated assembly calls it; nothing else should. Never throws into
    /// SimHub's motion loop: a failure of the HMA150 part is logged once and that part skipped.
    /// </summary>
    public sealed class Hma150MotionCompensationGate
    {
        private bool _faulted;

        internal Hma150MotionCompensationGate(object inner, MozaHma150Output owner)
        {
            Inner = inner;
            Owner = owner;
        }

        /// <summary>SimHub's MC this gate's wrapper forwards to.</summary>
        internal object Inner { get; }

        internal MozaHma150Output Owner { get; }

        /// <summary>Before SimHub's MC reads <paramref name="result"/>: the HMA150 pivot and driven pose.</summary>
        public void Before(CompositeGeometryResult result)
        {
            if (_faulted) return;
            try { Owner.ApplyMotionCompensation(result); }
            catch (Exception ex)
            {
                _faulted = true;
                MozaLog.Warn($"[AZOM/Motion] VR motion compensation: HMA150 pivot and driven pose disabled after an error: {ex.Message}");
            }
        }

        /// <summary>After SimHub's MC: SimHub's own pose back into <paramref name="result"/>.</summary>
        public void After(CompositeGeometryResult result)
        {
            try { Hma150MotionCompensation.Restore(result); }
            catch (Exception) { /* nothing SimHub's loop should see */ }
        }
    }
}
