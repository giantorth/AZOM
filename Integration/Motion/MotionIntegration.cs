using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using MozaPlugin.Devices.Motion;
using MozaPlugin.Diagnostics;
using SimHub.Plugins;

namespace MozaPlugin.Integration.Motion
{
    internal enum MotionSetupStatus
    {
        Unknown,
        MotionPluginDisabled,
        OutputNotAdded,
        OutputAdded,
    }

    /// <summary>
    /// The only entry point from plugin code into SimHub.Plugins.Motion types. That API
    /// is undocumented and can change in any SimHub release, so every call is guarded:
    /// the Motion-typed work lives in no-inline methods, which the JIT compiles only when
    /// called, inside a try. A load failure (TypeLoadException / MissingMethodException)
    /// is logged once and disables the integration; the rest of the plugin keeps working.
    /// </summary>
    internal static class MotionIntegration
    {
        private static volatile bool s_broken;

        /// <summary>Whether the active SimHub Motion setup contains an enabled HMA150 output.</summary>
        public static MotionSetupStatus GetSetupStatus(PluginManager? pluginManager)
        {
            if (s_broken || pluginManager == null) return MotionSetupStatus.Unknown;
            try { return GetSetupStatusCore(pluginManager); }
            catch (Exception ex) { Disable(ex); return MotionSetupStatus.Unknown; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static MotionSetupStatus GetSetupStatusCore(PluginManager pluginManager)
        {
            var motion = pluginManager.GetPlugin<SimHub.Plugins.Motion.MotionPlugin>();
            if (motion == null) return MotionSetupStatus.MotionPluginDisabled;
            var outputs = motion.MotionPluginSettings?.CurrentDevice?.Output?.AggregatedOutputs;
            if (outputs == null) return MotionSetupStatus.OutputNotAdded;
            return outputs.Any(o => o.IsEnabled && o.Output is MozaHma150Output)
                ? MotionSetupStatus.OutputAdded
                : MotionSetupStatus.OutputNotAdded;
        }

        /// <summary>
        /// SimHub's per-setup start mode defaults to "Last": a setup that was enabled when
        /// SimHub closed is enabled again at the next launch, and for the HMA150 that means the
        /// platform lifts to its ready position as soon as SimHub opens. Once per setup that
        /// has an enabled HMA150 output, switch "Last" to "Off" so motion only starts when the
        /// user presses Enable, like Motion Manager's Start. Setups already handled are kept
        /// in <paramref name="handledSetups"/>, so a user who sets it back keeps their choice.
        /// SimHub reads the start mode only at launch, so this takes effect from the next one.
        /// Returns true when <paramref name="handledSetups"/> changed (caller saves settings).
        /// </summary>
        public static bool DefaultStartModeToOff(PluginManager? pluginManager, ICollection<string>? handledSetups)
        {
            if (s_broken || pluginManager == null || handledSetups == null) return false;
            try { return DefaultStartModeToOffCore(pluginManager, handledSetups); }
            catch (Exception ex) { Disable(ex); return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool DefaultStartModeToOffCore(PluginManager pluginManager, ICollection<string> handledSetups)
        {
            var motion = pluginManager.GetPlugin<SimHub.Plugins.Motion.MotionPlugin>();
            var device = motion?.MotionPluginSettings?.CurrentDevice;
            var outputs = device?.Output?.AggregatedOutputs;
            if (device == null || outputs == null
                || !outputs.Any(o => o.IsEnabled && o.Output is MozaHma150Output))
                return false;

            string setupId = device.DeviceId.ToString();
            if (handledSetups.Contains(setupId)) return false;

            var power = device.PowerSettings;
            if (power == null) return false;
            if (power.StartMode == Simhub.Plugins.Motion.Models.OutputStartMode.Last)
            {
                power.StartMode = Simhub.Plugins.Motion.Models.OutputStartMode.Off;
                motion!.SaveSettings();
                MozaLog.Info("[AZOM/Motion] SimHub Motion start mode for the HMA150 setup changed from "
                    + "\"Last\" to \"Off\": motion no longer re-enables itself when SimHub starts");
            }
            handledSetups.Add(setupId);
            return true;
        }

        private static volatile bool s_migrationQueued, s_migrationFailed;

        /// <summary>
        /// Put <see cref="MozaHma150Geometry"/> in place of SimHub's stock 6DOFs Bypass in the active setup
        /// when it has an enabled HMA150 output, with the same settings and add-on axes and the capacities
        /// held to the platform's limits (<see cref="MozaHma150BypassGeometry.ApplyLimits"/>). SimHub saves
        /// it as the stock bypass (<see cref="StockBypassJsonWriter"/>), so this runs every session. Only
        /// while that setup's motion is off, since a new geometry starts its axis limiting afresh, and on
        /// SimHub's UI thread, where its own geometry picker swaps geometries. Checked every reconnect tick.
        /// </summary>
        public static void MigrateGeometry(PluginManager? pluginManager)
        {
            if (s_broken || s_migrationFailed || s_migrationQueued || pluginManager == null) return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            try { if (!GeometryMigrationDueCore(pluginManager)) return; }
            catch (Exception ex) { Disable(ex); return; }
            s_migrationQueued = true;
            dispatcher.BeginInvoke((Action)(() =>
            {
                try { MigrateGeometryCore(pluginManager); }
                catch (Exception ex) when (ex is TypeLoadException || ex is MissingMemberException) { Disable(ex); }
                catch (Exception ex)
                {
                    s_migrationFailed = true;
                    MozaLog.Warn("[AZOM/Motion] Could not switch the SimHub Motion setup to the HMA150 geometry: "
                        + $"{ex.GetType().Name}: {ex.Message}");
                }
                finally { s_migrationQueued = false; }
            }));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool GeometryMigrationDueCore(PluginManager pluginManager) => StockBypassSetup(pluginManager) != null;

        // The active setup when it is due: an enabled HMA150 output on the stock 6DOFs Bypass, motion off.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Simhub.Plugins.Motion.Settings.MotionDevice? StockBypassSetup(PluginManager pluginManager)
        {
            var device = pluginManager.GetPlugin<SimHub.Plugins.Motion.MotionPlugin>()?.MotionPluginSettings?.CurrentDevice;
            if (device == null || device.IsEnabled || device.Output?.IsStarted == true
                || device.Geometry?.GetType() != typeof(SimHub.Plugins.Motion.Geometry.Composites.GenericGeometry6DOFsBypass))
                return null;
            var outputs = device.Output?.AggregatedOutputs;
            return outputs != null && outputs.Any(o => o.IsEnabled && o.Output is MozaHma150Output) ? device : null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MigrateGeometryCore(PluginManager pluginManager)
        {
            var motion = pluginManager.GetPlugin<SimHub.Plugins.Motion.MotionPlugin>();
            var device = StockBypassSetup(pluginManager);
            if (motion == null || device == null) return;
            var stock = device.Geometry;
            var geometry = ToHma150Geometry(stock);
            device.SetGeometry(SimHub.Plugins.Motion.Models.MotionTarget.Primary, geometry);
            // Saved as the stock bypass, so the file changes only when the capacities were held to the limits.
            if (!Newtonsoft.Json.Linq.JToken.DeepEquals(Newtonsoft.Json.Linq.JObject.FromObject(stock),
                    Newtonsoft.Json.Linq.JObject.FromObject(geometry)))
                motion.SaveSettings();
            MozaLog.Info("[AZOM/Motion] HMA150 geometry in place of SimHub's 6DOFs Bypass "
                + "(VR motion compensation pivot and platform tilt, platform limits as capacities, no yaw, surge or sway)");
        }

        private static volatile bool s_axisLimitsQueued, s_axisLimitsFailed;
        private static volatile string? s_axisLimitsSetup;   // last setup found done, so the tick skips it

        /// <summary>
        /// Once per SimHub Motion setup on the HMA150 geometry with an enabled HMA150 output: turn on its
        /// pitch, roll and heave axis limits at how far the platform goes on each axis alone
        /// (<see cref="MozaMotionController.TryAxisReach"/>), so SimHub's pose, which the output streams
        /// 1:1 and which VR motion compensation and the pose readout show, stays where the platform
        /// follows it. A limit already on is kept. Setups done are kept in <paramref name="handledSetups"/>,
        /// so the limits are the user's afterwards; <paramref name="changed"/> runs when it grows (caller
        /// saves settings). Needs the rig size and Max Available Stroke from the controller and the
        /// geometry in place (<see cref="MigrateGeometry"/>, queued before this). On SimHub's UI thread,
        /// as its own axis limiting editor. Checked every reconnect tick.
        /// </summary>
        public static void PresetAxisLimits(PluginManager? pluginManager, ICollection<string>? handledSetups,
            MozaMotionController lane, Action changed)
        {
            if (s_broken || s_axisLimitsFailed || s_axisLimitsQueued || pluginManager == null || handledSetups == null) return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || !lane.TryAxisReach(out double pitch, out double roll, out double heave)) return;
            try { if (!AxisLimitsDueCore(pluginManager)) return; }
            catch (Exception ex) { Disable(ex); return; }
            s_axisLimitsQueued = true;
            dispatcher.BeginInvoke((Action)(() =>
            {
                try { if (PresetAxisLimitsCore(pluginManager, handledSetups, pitch, roll, heave)) changed(); }
                catch (Exception ex) when (ex is TypeLoadException || ex is MissingMemberException) { Disable(ex); }
                catch (Exception ex)
                {
                    s_axisLimitsFailed = true;
                    MozaLog.Warn("[AZOM/Motion] Could not set the HMA150 setup's SimHub axis limits: "
                        + $"{ex.GetType().Name}: {ex.Message}");
                }
                finally { s_axisLimitsQueued = false; }
            }));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool AxisLimitsDueCore(PluginManager pluginManager)
        {
            var device = Hma150GeometrySetup(pluginManager, out _);
            return device != null && device.DeviceId.ToString() != s_axisLimitsSetup;
        }

        // The active setup on the HMA150 geometry with an enabled HMA150 output, and that geometry's settings.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Simhub.Plugins.Motion.Settings.MotionDevice? Hma150GeometrySetup(PluginManager pluginManager,
            out SimHub.Plugins.Motion.Geometry.G6Bypass.Geometry6DOFsBypassSettings? settings)
        {
            settings = null;
            var device = pluginManager.GetPlugin<SimHub.Plugins.Motion.MotionPlugin>()?.MotionPluginSettings?.CurrentDevice;
            if (device?.Geometry is not MozaHma150Geometry { BaseGeometry: MozaHma150BypassGeometry bypass }) return null;
            var outputs = device.Output?.AggregatedOutputs;
            if (outputs == null || !outputs.Any(o => o.IsEnabled && o.Output is MozaHma150Output)) return null;
            settings = bypass.Settings;
            return device;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool PresetAxisLimitsCore(PluginManager pluginManager, ICollection<string> handledSetups,
            double pitchDegrees, double rollDegrees, double heaveMm)
        {
            var motion = pluginManager.GetPlugin<SimHub.Plugins.Motion.MotionPlugin>();
            var device = Hma150GeometrySetup(pluginManager, out var settings);
            if (motion == null || device == null || settings == null) return false;
            string setupId = device.DeviceId.ToString();
            s_axisLimitsSetup = setupId;
            if (handledSetups.Contains(setupId)) return false;
            int turnedOn = MozaHma150BypassGeometry.ApplyAxisLimits(settings, pitchDegrees, rollDegrees, heaveMm);
            if (turnedOn > 0) motion.SaveSettings();
            handledSetups.Add(setupId);
            MozaLog.Info($"[AZOM/Motion] SimHub axis limits for the HMA150 setup: pitch ±{pitchDegrees:0.0}°, "
                + $"roll ±{rollDegrees:0.0}°, heave ±{heaveMm:0.0} mm ({turnedOn} turned on, any already on kept)");
            return true;
        }

        /// <summary>
        /// <paramref name="stock"/> (a 6DOFs Bypass) as the HMA150 geometry: copied through JSON, as SimHub
        /// saves and loads geometries, with the two types swapped, then the capacities held to the
        /// platform's limits. Throws when SimHub does not resolve the HMA150 types.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static MozaHma150Geometry ToHma150Geometry(SimHub.Plugins.Motion.Geometry.ICompositeGeometry stock)
        {
            var json = Newtonsoft.Json.Linq.JObject.FromObject(stock);
            json["TypeName"] = nameof(MozaHma150Geometry);
            ((Newtonsoft.Json.Linq.JObject)json["BaseGeometry"]!)["TypeName"] = nameof(MozaHma150BypassGeometry);
            var geometry = json.ToObject<SimHub.Plugins.Motion.Geometry.ICompositeGeometry>() as MozaHma150Geometry;
            if (geometry?.BaseGeometry is not MozaHma150BypassGeometry bypass)
                throw new InvalidOperationException("SimHub did not resolve the HMA150 geometry types");
            MozaHma150BypassGeometry.ApplyLimits(bypass.Settings, keepSmaller: true);
            return geometry;
        }

        /// <summary>
        /// Whether SimHub's Manual control (or its automated test cycles) or the Hop-in position is the
        /// motion source of the active setup: <c>MotionDevice.SimulatedMotionStateAggregator.IsEnabled</c>
        /// or <c>MotionDevice.HopInActive</c>.
        /// </summary>
        public static bool IsManualControlActive(PluginManager? pluginManager)
        {
            if (s_broken || pluginManager == null) return false;
            try { return IsManualControlActiveCore(pluginManager); }
            catch (Exception ex) { Disable(ex); return false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IsManualControlActiveCore(PluginManager pluginManager)
        {
            var motion = pluginManager.GetPlugin<SimHub.Plugins.Motion.MotionPlugin>();
            var device = motion?.MotionPluginSettings?.CurrentDevice;
            if (device == null) return false;
            // The Hop-in position is a held pose like a Manual control setting; in game mode the
            // controller would ignore its heave (it only reacts to shock movement, not a steady offset).
            return device.SimulatedMotionStateAggregator?.IsEnabled == true || device.HopInActive;
        }

        private static void Disable(Exception ex)
        {
            if (s_broken) return;
            s_broken = true;
            MozaLog.Warn($"[AZOM/Motion] SimHub Motion integration disabled — this SimHub version's "
                + $"motion API does not match: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
