using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Azom.Protocol;
using Azom.Telemetry.Display;

namespace UnitTests
{
    /// <summary>
    /// Golden bytes for every host frame builder that can run without a device: the
    /// output of each case below is compared with golden/frames.txt, recorded from the
    /// code before a refactor. UPDATE_GOLDEN=1 rewrites the file (only when the wire is
    /// meant to change).
    /// </summary>
    public static class FrameGoldenTests
    {
        private static IEnumerable<(string Name, Func<byte[]> Build)> Cases()
        {
            // MozaCommand (database-driven reads/writes).
            foreach (var name in new[] { "base-mcu-temp", "dash-send-telemetry", "cm2-live-bitmask", "pedals-throttle-dir", "wheel-send-rpm-telemetry" })
            {
                var cmd = MozaCommandDatabase.Get(name)!;
                yield return ($"cmd {name} read 0x12", () => cmd.BuildReadMessage(0x12) ?? Array.Empty<byte>());
                yield return ($"cmd {name} writeInt 0x14 0x7E", () => cmd.BuildWriteInt(0x14, 0x7E) ?? Array.Empty<byte>());
                yield return ($"cmd {name} write payload", () => cmd.BuildWriteMessage(0x17, new byte[] { 1, 0x7E, 3, 4, 5, 6, 7, 8 }.Take(Math.Max(1, cmd.PayloadBytes)).ToArray()) ?? Array.Empty<byte>());
            }

            // mBooster.
            yield return ("mbooster error-ack", () => MozaMBoosterProtocol.BuildErrorAckFrame(0x0028, 0x12));
            foreach (var e in new[] { MBoosterEffectId.Abs, MBoosterEffectId.Engine, MBoosterEffectId.Lockup })
            {
                yield return ($"mbooster motor {e}", () => MozaMBoosterProtocol.BuildMotorFrame(e, true, 0x7E, 0x1234, 0xFE7E));
                yield return ($"mbooster motor {e} off 0x1d", () => MozaMBoosterProtocol.BuildMotorFrame(e, false, 0, 0, 0, 0x1D));
                yield return ($"mbooster disable {e}", () => MozaMBoosterProtocol.BuildDisableFrame(e));
            }
            yield return ("mbooster road texture", () => MozaMBoosterProtocol.BuildRoadTextureFrame(true, 0x1234, 0x7E7E, 0x0102));
            yield return ("mbooster road texture off", () => MozaMBoosterProtocol.BuildRoadTextureFrame(false, 0, 0, 0, 0x1E));
            yield return ("mbooster g-force", () => MozaMBoosterProtocol.BuildGForceFrame(true, 0x0102, 0x7E00, 0x00FF));
            yield return ("mbooster keepalive", () => MozaMBoosterProtocol.BuildKeepalive());
            yield return ("mbooster keepalive 0x1d", () => MozaMBoosterProtocol.BuildKeepalive(0x1D));
            yield return ("mbooster segmented damping", () => MozaMBoosterProtocol.BuildSegmentedDampingFrame(0.25, 0.75, 0.3, 0.6, 10, 20, 30, 40, 50, 60));

            // S12 pedal haptics.
            foreach (var a in new[] { PedalHapticsAddressing.UsbDirect, PedalHapticsAddressing.Extended })
            {
                yield return ($"s12 set {a}", () => MozaPedalHapticsProtocol.BuildSetFrame(a, 1, 2, true, 120, 45.5, 0.8));
                yield return ($"s12 set off {a}", () => MozaPedalHapticsProtocol.BuildSetFrame(a, 0, 1, false, 0, 0, 0));
                yield return ($"s12 road {a}", () => MozaPedalHapticsProtocol.BuildRoadTextureFrame(a, 2, true, 63, 0.5));
                yield return ($"s12 disable {a}", () => MozaPedalHapticsProtocol.BuildDisableFrame(a, 1, 3));
                yield return ($"s12 query {a}", () => MozaPedalHapticsProtocol.BuildQueryFrame(a, 1, 3));
            }

            // HMA150 motion.
            yield return ("motion build", () => MozaFrame.Build(0x1E, 0x12, 0x03, 0x7E));
            yield return ("motion set mode", () => MozaMotionProtocol.BuildSetMode(MotionMode.TravelSelfCheck));
            yield return ("motion mode poll", () => MozaMotionProtocol.BuildModePoll());
            yield return ("motion controller status", () => MozaMotionProtocol.BuildControllerStatus());
            yield return ("motion port status", () => MozaMotionProtocol.BuildPortStatus(2));
            yield return ("motion run state read", () => MozaMotionProtocol.BuildRunStateRead());
            yield return ("motion run state", () => MozaMotionProtocol.BuildRunState(MotionRunState.Run, 1));
            yield return ("motion identify", () => MozaMotionProtocol.BuildIdentifyPort(3));
            yield return ("motion presence", () => MozaMotionProtocol.BuildPresence(0x14));
            yield return ("motion notification ack", () => MozaMotionProtocol.BuildNotificationAck(1, 2, 3));
            yield return ("motion counts read", () => MozaMotionProtocol.BuildCountsRead());
            yield return ("motion port role read", () => MozaMotionProtocol.BuildPortRoleRead(1));
            yield return ("motion port role write", () => MozaMotionProtocol.BuildPortRoleWrite(1, MotionCorner.RearLeft));
            yield return ("motion effect slot", () => MozaMotionProtocol.BuildEffectSlot(2, 0.5f, 0.25f));
            yield return ("motion road detail", () => MozaMotionProtocol.BuildRoadDetail(0.75f, 0.1f));
            yield return ("motion effect slot read", () => MozaMotionProtocol.BuildEffectSlotRead(2));
            yield return ("motion manual setpoint", () => MozaMotionProtocol.BuildManualSetpoint(1, -3.5f));
            yield return ("motion road detail read", () => MozaMotionProtocol.BuildRoadDetailRead());
            yield return ("motion global read", () => MozaMotionProtocol.BuildGlobalRead(4));
            yield return ("motion global write", () => MozaMotionProtocol.BuildGlobalWrite(4, 12.25f));
            yield return ("motion rig read", () => MozaMotionProtocol.BuildRigDimensionsRead());
            yield return ("motion rig write", () => MozaMotionProtocol.BuildRigDimensionsWrite(1200f, 600f));
            yield return ("motion device type", () => MozaMotionProtocol.BuildDeviceType());
            yield return ("motion lighting write", () => MozaMotionProtocol.BuildLightingWrite(1, 3, 0x7E, 0x10, 0x20));
            yield return ("motion lighting read", () => MozaMotionProtocol.BuildLightingRead(1, 3));
            int probe = 0;
            foreach (var f in MozaMotionProtocol.BuildIdentityProbes())
            {
                var copy = f;
                yield return ($"motion identity probe {probe++}", () => copy);
            }
            var tf = new MotionTelemetryFrame { BrakePercent = 40, ThrottlePercent = 126, Flags = 3, IsPosition = false };
            for (int i = 0; i < MotionTelemetryFrame.FieldCount; i++) tf.Fields[i] = i * 1.5f - 4f;
            yield return ("motion telemetry", () => MozaMotionProtocol.BuildTelemetryFrame(tf));
            yield return ("motion telemetry pose", () => MozaMotionProtocol.BuildTelemetryFrame(tf, 1.25f, -2.5f, 30f));
            yield return ("motion engine vib", () => MozaMotionProtocol.BuildEngineVibration(45f, 0.6f, 0.8f, 1.0f));
            yield return ("motion engine vib pitched", () => MozaMotionProtocol.BuildEngineVibration(45f, 0.6f, 0.8f, 1.0f, 1.5f, 0.7f));
            yield return ("motion engine vib silent", () => MozaMotionProtocol.BuildEngineVibrationSilent());

            // Wheelbase LFE.
            foreach (var id in new[] { MozaBaseLfeProtocol.LfeEffect.Engine, MozaBaseLfeProtocol.LfeEffect.Abs, MozaBaseLfeProtocol.LfeEffect.Gearshift })
            {
                yield return ($"lfe frame {id}", () => MozaBaseLfeProtocol.BuildFrame(id, true, 0x0102, 0x7E7E, 0x8000));
                yield return ($"lfe disable {id}", () => MozaBaseLfeProtocol.BuildDisable(id));
            }

            // FSR1 / CM1 display emitters.
            yield return ("fsr1 select", () => Fsr1DisplayEmitter.BuildSelect(3));
            int bi = 0;
            foreach (var f in Fsr1DisplayEmitter.BuildBrightness(55))
            {
                var copy = f;
                yield return ($"fsr1 brightness {bi++}", () => copy);
            }
            foreach (var dash in Fsr1DashboardCatalog.Dashboards.Take(3))
            {
                var d = dash;
                yield return ($"fsr1 declaration {d.RecordType:X2}", () => Fsr1DisplayEmitter.BuildDeclaration(d));
                yield return ($"fsr1 probe {d.RecordType:X2}", () => Fsr1DisplayEmitter.BuildProbeRecord(d, 6, 0x7E));
                var part = Fsr1DashboardCatalog.ResolvePartition(d);
                yield return ($"fsr1 record {d.RecordType:X2}", () => Fsr1DisplayEmitter.BuildRecord(d, part,
                    s => s.Field.MaskBit == 2 ? (long?)null : 0x7E + s.Offsets.FirstOrDefault()));
                yield return ($"fsr1 span {d.RecordType:X2}", () => Fsr1DisplayEmitter.BuildProbeSpanRecord(d, 5, 8, 0x7E));
                yield return ($"fsr1 bit probe {d.RecordType:X2}", () => Fsr1DisplayEmitter.BuildBitProbeRecord(d, part,
                    s => 3, 50, 5, 0x15, true));
            }
            yield return ("cm1 select", () => Cm1DisplayEmitter.BuildSelect(4));
            yield return ("cm1 values", () => Cm1DisplayEmitter.BuildValueFrame(Cm1DisplayEmitter.GroupPrimary, new[]
            {
                new Cm1DisplayEmitter.Record(new byte[] { 0x01, 0x7E }, 1234.5f),
                new Cm1DisplayEmitter.Record(new byte[] { 0x02, 0x03 }, -1f),
            }));
            yield return ("cm1 int values", () => Cm1DisplayEmitter.BuildValueFrame(Cm1DisplayEmitter.GroupPrimary, new[]
            {
                Cm1DisplayEmitter.Encode(Cm1DashboardCatalog.ByFieldId("f534")!, 8000),
                Cm1DisplayEmitter.Encode(Cm1DashboardCatalog.ByFieldId("f535")!, -1),
                Cm1DisplayEmitter.Encode(Cm1DashboardCatalog.ByFieldId("f531")!, 99.6),
            }));
            yield return ("cm1 ping", () => Cm1DisplayEmitter.SessionPing);
            yield return ("cm1 presence", () => Cm1DisplayEmitter.PresenceProbe);
            yield return ("fsr1 keepalive", () => Fsr1DisplayEmitter.Keepalive43);
        }

        private static string GoldenPath =>
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "golden", "frames.txt");

        public static void TestFramesMatchGolden()
        {
            var lines = Cases().Select(c =>
            {
                string hex;
                try { hex = Assert.Hex(c.Build()); }
                catch (Exception ex) { hex = "THROWS " + ex.GetType().Name; }
                return $"{c.Name} = {hex}";
            }).ToList();
            var dupes = lines.Select(l => l.Substring(0, l.IndexOf(" = "))).GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.True(dupes.Count == 0, "duplicate case names: " + string.Join(", ", dupes));
            string path = Path.GetFullPath(GoldenPath);
            if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
            {
                File.WriteAllLines(path, lines);
                return;
            }
            Assert.True(File.Exists(path), $"no golden file at {path} (run once with UPDATE_GOLDEN=1)");
            var golden = File.ReadAllLines(path);
            var diffs = new List<string>();
            var goldenByName = golden.ToDictionary(l => l.Substring(0, l.IndexOf(" = ")), l => l);
            foreach (var l in lines)
            {
                string name = l.Substring(0, l.IndexOf(" = "));
                if (!goldenByName.TryGetValue(name, out var g)) diffs.Add("new case: " + l);
                else if (g != l) diffs.Add($"changed: {name}\n  was {g.Substring(g.IndexOf(" = ") + 3)}\n  now {l.Substring(l.IndexOf(" = ") + 3)}");
            }
            foreach (var name in goldenByName.Keys.Except(lines.Select(l => l.Substring(0, l.IndexOf(" = ")))))
                diffs.Add("missing case: " + name);
            Assert.True(diffs.Count == 0, string.Join("\n", diffs));
        }
    }
}
