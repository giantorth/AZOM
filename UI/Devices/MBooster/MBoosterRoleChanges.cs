using System;
using System.Collections.Generic;
using Azom.Devices.MBooster;

namespace Azom.UI
{
    /// <summary>
    /// A pedal role change, shared by the mBooster panel's pedal rows and the
    /// Pedals tab's passive-pedal pickers. A pedal already holding the new role
    /// swaps to the edited pedal's old one (<see cref="SwapPartner"/>).
    /// </summary>
    internal static class MBoosterRoleChanges
    {
        internal readonly struct Result
        {
            internal Result(bool applied, bool hardwareSwap, int partnerAxis, int newAxis, int roleMapVersion)
            {
                Applied = applied; HardwareSwap = hardwareSwap; PartnerAxis = partnerAxis;
                NewAxis = newAxis; RoleMapVersion = roleMapVersion;
            }

            /// <summary>False when the hardware refused the change.</summary>
            internal bool Applied { get; }
            /// <summary>The units hold the roles: the pedals move once the role map reads back.</summary>
            internal bool HardwareSwap { get; }
            /// <summary>The axis that swapped to the old role, or -1.</summary>
            internal int PartnerAxis { get; }
            /// <summary>The axis the edited pedal reports on after a hardware swap.</summary>
            internal int NewAxis { get; }
            /// <summary>The lane's role-map version right after the write.</summary>
            internal int RoleMapVersion { get; }
        }

        internal static Result Apply(AzomPlugin plugin, string identity, int axisIndex, MBoosterRole role)
        {
            var s = plugin.GetOrCreateMBoosterSettings(identity);
            var controller = plugin.MBoosterRegistry?.FindByIdentity(identity);
            int axisCount = controller?.AxisSlotCount ?? 1;
            int connectedAxisCount = controller?.ConnectedAxisCount ?? 1;
            if (controller != null && controller.DeviceRolesKnown)
                return ChangeDeviceRole(plugin, controller, s, axisIndex, role);

            int partner = SwapPartner(s, connectedAxisCount, axisCount, axisIndex, role, out var partnerRole);
            // A motor pedal's role lives on its unit — write it there too, as
            // Pit House does. Both pedals of a swap are resolved before either
            // is written; a passive pedal keeps the profile-only role.
            if (controller != null)
            {
                var writes = new List<(int Axis, int Role)>();
                if (role != MBoosterRole.Disabled) writes.Add((axisIndex, MBoosterDeviceController.RoleIndexOf(role)));
                if (partner >= 0 && partnerRole != MBoosterRole.Disabled) writes.Add((partner, MBoosterDeviceController.RoleIndexOf(partnerRole)));
                if (writes.Count > 0) controller.WriteAxisRoles(writes);
            }
            SetPedalRole(s, connectedAxisCount, axisCount, axisIndex, role);
            if (partner >= 0)
            {
                SetPedalRole(s, connectedAxisCount, axisCount, partner, partnerRole);
                MozaLog.Info($"[AZOM/mBooster] {identity}: axis {axisIndex} -> {role}, axis {partner} swapped to {partnerRole}");
            }
            plugin.SaveSettings();
            // Max Force/Deadzone bounds follow the pedal's hardware (active
            // 0-200kg / 0-37kg, passive 4-20kg / 0-8kg) — a pedal whose type
            // verdict changed may still carry a stored value outside its
            // range. Clamp it into range and re-push immediately, targeting
            // THIS specific axis (not necessarily the selected one). Left
            // alone, the stored value and the slider disagree until the user
            // happens to drag it, and the Pedal Feel curve plots against a span
            // the hardware isn't using.
            if (role != MBoosterRole.Disabled && controller != null)
            {
                var cfg = MozaMBoosterRegistry.GetOrCreatePedalConfig(s, axisIndex, controller.SoleConnectedAxis());
                if (cfg != null && ClampForceRanges(cfg, controller.IsAxisMotorized(axisIndex)))
                {
                    plugin.SaveSettings();
                    PushFeelCurve(plugin, cfg, controller, axisIndex);
                }
            }
            return new Result(true, false, partner, axisIndex, 0);
        }

        /// <summary>
        /// Role change on a lane whose roles the hardware holds
        /// (<see cref="MBoosterDeviceController.DeviceRolesKnown"/>): swap it
        /// on the units — the pedal moves to the new role's HID axis and the
        /// pedal holding that role takes the old one. Disabled is not a role the
        /// hardware has, so it is refused. A lone pedal's role is also kept on
        /// the profile (see <see cref="MBoosterDeviceController.SyncPedalRole"/>).
        /// </summary>
        private static Result ChangeDeviceRole(AzomPlugin plugin, MBoosterDeviceController controller,
            MBoosterDeviceSettings s, int axisIndex, MBoosterRole role)
        {
            int roleIdx = MBoosterDeviceController.RoleIndexOf(role);
            bool motorized = controller.IsAxisMotorized(axisIndex);
            bool lone = controller.ConnectedAxisCount <= 1;
            if (roleIdx < 0 || !controller.AssignAxisRole(axisIndex, roleIdx))
                return new Result(false, true, -1, axisIndex, controller.RoleMapVersion);
            if (lone) s.Role = role;
            int newAxis = controller.AxisAfterRoleChange(axisIndex, roleIdx);
            int version = controller.RoleMapVersion;

            // The pedal now reports on newAxis, so its config is that axis's.
            // Clamp it to this pedal's hardware range; the re-apply that
            // follows the role-map read-back pushes it to the right unit.
            var cfg = MozaMBoosterRegistry.GetOrCreatePedalConfig(
                s, newAxis, lone ? newAxis : controller.SoleConnectedAxis());
            if (cfg != null) ClampForceRanges(cfg, motorized);
            plugin.SaveSettings();
            return new Result(true, true, -1, newAxis, version);
        }

        // Hardware, not role — reassigning an ACTIVE pedal from brake to throttle
        // must not clamp its load-cell value down to a spring pedal's ceiling
        // (that clamp, plus the slider's own coercion, is what walked Max Force
        // to 24kg in bug reports ARE6993X / QQS3MVDS). True when anything moved.
        private static bool ClampForceRanges(IMBoosterPedalConfig cfg, bool motorized)
        {
            MBoosterUiConstants.ForceRanges(motorized, out float mfMin, out float mfMax, out float dzMin, out float dzMax);
            bool clamped = false;
            if (cfg.MaxForceKg >= 0)
            {
                float mf = Math.Max(mfMin, Math.Min(mfMax, cfg.MaxForceKg));
                if (Math.Abs(mf - cfg.MaxForceKg) > 0.0001f) { cfg.MaxForceKg = mf; clamped = true; }
            }
            if (cfg.DeadzoneKg >= 0)
            {
                float dz = Math.Max(dzMin, Math.Min(dzMax, cfg.DeadzoneKg));
                if (Math.Abs(dz - cfg.DeadzoneKg) > 0.0001f) { cfg.DeadzoneKg = dz; clamped = true; }
            }
            return clamped;
        }

        /// <summary>
        /// Park a Deadzone/Max Force feel-curve write on a SPECIFIC pedal, not
        /// necessarily the one selected in the UI. Singleton Pedal Feel hardware:
        /// a passive pedal's push would overwrite the active pedal's registers.
        /// </summary>
        internal static void PushFeelCurve(AzomPlugin plugin, IMBoosterPedalConfig s, MBoosterDeviceController controller,
            int axisIndex, MBoosterFeelPushGuard guard = MBoosterFeelPushGuard.None)
        {
            if (!controller.IsAxisMotorized(axisIndex)) return;
            if (!controller.TryCalibDeviceForAxis(axisIndex, out byte dev)) return;
            // Resolved when the coalesced write runs: the automatic bite point
            // curve when it applies, else the stored one.
            controller.QueueCalibWrite(MBoosterDeviceController.FeelCurveWriteKey(dev), () =>
                plugin.PushResolvedFeelCurve(s, controller, axisIndex, dev, guard: guard));
        }

        /// <summary>
        /// Persist one pedal's role. <paramref name="rawAxisCount"/> sizes the
        /// <see cref="MBoosterDeviceSettings.AxisRoles"/> array (it's indexed by
        /// HID axis index, so it must cover every axis, wired or not), while
        /// <paramref name="connectedAxisCount"/> is what role RESOLUTION uses —
        /// the same split every other caller makes (see
        /// <see cref="MBoosterDeviceController.ConnectedAxisCount"/>). Passing
        /// the raw count to both seeded the array with axis-order defaults
        /// instead of each pedal's own resolved role, baking in a wrong (and
        /// sometimes duplicated) set the moment the user touched any one dropdown.
        /// </summary>
        private static void SetPedalRole(
            MBoosterDeviceSettings s, int connectedAxisCount, int rawAxisCount, int axisIndex, MBoosterRole role)
        {
            if (connectedAxisCount <= 1) { s.Role = role; return; }
            int length = Math.Max(rawAxisCount, axisIndex + 1);
            var roles = s.AxisRoles;
            if (roles == null || roles.Length != length)
            {
                var seeded = new MBoosterRole[length];
                for (int i = 0; i < length; i++)
                    seeded[i] = MozaMBoosterRegistry.ResolveAxisRole(s, i, connectedAxisCount);
                s.AxisRoles = roles = seeded;
            }
            if (axisIndex >= 0 && axisIndex < roles.Length)
                roles[axisIndex] = role;
        }

        /// <summary>
        /// The other axis of the lane that already holds <paramref name="role"/>,
        /// or -1. It takes the edited axis's old role, or the first role no axis
        /// holds if that was Disabled, so a lane keeps distinct roles (Pit House's
        /// unit map goes 1/2/3 → 2/1/3 the same way).
        /// </summary>
        private static int SwapPartner(
            MBoosterDeviceSettings s, int connectedAxisCount, int rawAxisCount, int axisIndex,
            MBoosterRole role, out MBoosterRole partnerRole)
        {
            partnerRole = MBoosterRole.Disabled;
            if (connectedAxisCount <= 1 || role == MBoosterRole.Disabled) return -1;
            int length = Math.Max(rawAxisCount, axisIndex + 1);
            var current = new MBoosterRole[length];
            for (int i = 0; i < length; i++)
                current[i] = MozaMBoosterRegistry.ResolveAxisRole(s, i, connectedAxisCount);
            int partner = Array.FindIndex(current, (r) => r == role);
            if (partner == axisIndex) partner = Array.FindIndex(current, axisIndex + 1, (r) => r == role);
            if (partner < 0) return -1;
            partnerRole = current[axisIndex];
            if (partnerRole == MBoosterRole.Disabled)
            {
                current[axisIndex] = role;
                foreach (var r in new[] { MBoosterRole.Throttle, MBoosterRole.Brake, MBoosterRole.Clutch })
                    if (Array.IndexOf(current, r) < 0) { partnerRole = r; break; }
            }
            return partner;
        }
    }
}
