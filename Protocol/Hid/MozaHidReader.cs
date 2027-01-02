using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HidSharp;

namespace Azom.Protocol
{
    /// <summary>Per-device class for the HID reader's routing decision.</summary>
    internal enum MozaHidClass
    {
        /// <summary>Wheelbase / pedals / handbrake / hub — standard usage→field mapping.</summary>
        Standard = 0,
        /// <summary>
        /// mBooster Pedals (PID 0x0008) — single axis, position routed via
        /// <c>MBoosterAxisChanged</c> event so the registry can fan it out
        /// to whichever role the user picked. Direct usage→field assignment
        /// is skipped for this class.
        /// </summary>
        MBooster = 1,
        /// <summary>
        /// Pedals plugged STRAIGHT into the PC (their own VID 0x346E PID 0x0001/
        /// 0x0003/0x0011 HID), NOT through a wheelbase — and the S12 pedal
        /// vibration unit (PID 0x002F), whose HID is the pedal set wired into it.
        /// Their 3-axis HID layout
        /// (Rx/Ry/Rz = 0x33/0x34/0x35) differs from the base's pedal layout
        /// (Z/Rz/Slider), so the Standard usage→field switch would route them to
        /// paddle/brake fields. This class maps them to throttle/brake/clutch.
        /// </summary>
        Pedals = 2,
        /// <summary>
        /// MOZA Multi-Function Stalks (PID 0x0024) — a 28-button HID joystick.
        /// Its buttons are routed to <c>MozaData.StalksButtonStates</c> (NOT the
        /// shared wheel button array) and surfaced as edge events via
        /// <c>StalksButtonChanged</c> so the truck-sim keyboard feature can read
        /// them without colliding with the wheel's own button indices.
        /// </summary>
        Stalks = 3,
        /// <summary>
        /// AB9 / AB6 active shifter (PID 0x1000 / 0x1002). Only its buttons are
        /// read — one per gear (see docs/protocol/devices/ab9-shifter.md § HID
        /// input report) — into <c>MozaData.Ab9ButtonStates</c>, never the wheel
        /// button array. Its axes are idle and not consumed.
        /// </summary>
        Ab9 = 4,
        /// <summary>
        /// MOZA FCS farming panel (PID 0x0030): six axes and 128 buttons routed to
        /// <c>MozaData.Fcs</c> only — never the steering, paddle, pedal or wheel
        /// button fields. Games bind the joystick directly.
        /// </summary>
        Fcs = 5,
    }

    /// <summary>Reads physical input positions from Moza HID devices (VID 0x346E).</summary>
    internal sealed class MozaHidReader : IDisposable
    {
        // HID usage IDs (page << 16 | usage)
        private const uint UsageX      = 0x00010030; // GenericDesktop.X      → steering
        private const uint UsageY      = 0x00010031; // GenericDesktop.Y      → combined paddles
        private const uint UsageZ      = 0x00010032; // GenericDesktop.Z      → throttle
        private const uint UsageRx     = 0x00010033; // GenericDesktop.Rx     → right paddle
        private const uint UsageRy     = 0x00010034; // GenericDesktop.Ry     → left paddle
        private const uint UsageRz     = 0x00010035; // GenericDesktop.Rz     → brake
        private const uint UsageSlider = 0x00010036; // GenericDesktop.Slider → clutch   (kernel: ABS_THROTTLE)
        private const uint UsageDial   = 0x00010037; // GenericDesktop.Dial   → handbrake (Wine maps ABS_RUDDER here)
        private const uint UsageSimRud = 0x000200BA; // Simulation.Rudder     → handbrake (native Windows)
        private const uint UsageSimThr = 0x000200BB; // Simulation.Throttle   → clutch   (winebus udev backend maps ABS_THROTTLE here)

        private static readonly uint[] TrackedUsages = { UsageX, UsageY, UsageZ, UsageRx, UsageRy, UsageRz, UsageSlider, UsageDial, UsageSimRud, UsageSimThr };

        private readonly MozaData _data;
        private Thread? _thread;
        private volatile bool _stop;
        private long _hidParseErrorCount;

        /// <summary>
        /// Fires when an mBooster's HID axis changes. Args: device identity
        /// (extracted USB parent instance segment from
        /// <see cref="HidDevice.DevicePath"/>); Windows Container ID of the HID
        /// interface (identical to the CDC lane's — used to pair HID↔CDC across
        /// multiple lanes; "" when unavailable); axis index (0 = the master
        /// unit's pedal, 1 = 2nd chained device, 2 = 3rd — a stable order by
        /// ascending GenericDesktop usage id, since a chain host reports all
        /// its pedals as separate axes on one HID report); normalized position
        /// in [0, 1]. Subscribed by <c>MozaMBoosterRegistry.OnHidAxisUpdate</c>
        /// which routes each axis into MozaData by its per-axis role.
        /// </summary>
        public event Action<string, string, int, double>? MBoosterAxisChanged;

        /// <summary>
        /// Fires on every MOZA Stalks button edge: (0-based button index, pressed).
        /// Raised on the HID read thread. Consumed by the truck-sim keyboard
        /// controller (<c>StalksTruckSimController</c>) for low-latency momentary
        /// key output; also mirrored into <c>MozaData.StalksButtonStates</c>.
        /// </summary>
        public event Action<int, bool>? StalksButtonChanged;

        /// <summary>
        /// Which HID device carries the pedal axes, by PID: null = unknown (any
        /// device may write them), true = this device has the pedals, false =
        /// another device does. A wheelbase's report keeps its pedal axes with no
        /// pedals attached, and their resting value would otherwise pin the bars.
        /// Called per report on the HID read threads.
        /// </summary>
        public Func<ushort, bool?>? PedalAxesSource { get; set; }

        // Live HidStreams so Dispose can force-close silent devices' blocked reads.
        private readonly object _streamsLock = new object();
        private readonly List<HidStream> _liveStreams = new List<HidStream>();
        // PID of each live stream, for the Wine HID diagnostics (WineHidDiagnostics).
        private readonly Dictionary<HidStream, ushort> _livePids = new Dictionary<HidStream, ushort>();

        /// <summary>PIDs of the MOZA HID devices currently open and being read.</summary>
        public ushort[] OpenPidsSnapshot()
        {
            lock (_streamsLock) return _livePids.Values.Distinct().ToArray();
        }

        /// <summary>MOZA HID streams currently open.</summary>
        public int OpenStreamCount
        {
            get { lock (_streamsLock) return _liveStreams.Count; }
        }

        private void TrackStream(HidStream stream, ushort pid)
        {
            lock (_streamsLock)
            {
                _liveStreams.Add(stream);
                _livePids[stream] = pid;
            }
        }

        private void UntrackStream(HidStream stream)
        {
            lock (_streamsLock)
            {
                _liveStreams.Remove(stream);
                _livePids.Remove(stream);
            }
        }

        public MozaHidReader(MozaData data)
        {
            _data = data;
        }

        private volatile bool _disposed;

        public void Start()
        {
            if (_disposed) return;
            if (_thread != null) return;
            _stop = false;
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "MozaHidReader",
            };
            _thread.Start();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stop = true;

            // Force-close every live stream so any HidSharp internal reader
            // wedged in stream.Read throws and the owning ReadDevice thread
            // exits its wait loop.
            HidStream[] snapshot;
            lock (_streamsLock) snapshot = _liveStreams.ToArray();
            foreach (var s in snapshot)
            {
                try { s.Close(); } catch { }
            }

            try { _thread?.Join(2000); } catch { }
            _thread = null;
            _data.IsHidConnected = false;
            _data.IsAb9HidConnected = false;
            _data.Fcs.IsHidConnected = false;
        }

        /// <summary>
        /// Returns the current wheel position in degrees, where 0 is center
        /// and ±(maxAngleDeg/2) is full lock.
        /// </summary>
        public double GetCurrentAngleDegrees(int maxAngleDeg)
        {
            if (!_data.IsHidConnected) return 0.0;
            int min = _data.SteeringAngleRawMin;
            int max = _data.SteeringAngleRawMax;
            int range = max - min;
            if (range <= 0) return 0.0;
            int raw = _data.SteeringAngleRaw;
            double normalized = ((raw - min) / (double)range) * 2.0 - 1.0;
            return normalized * (maxAngleDeg / 2.0);
        }

        /// <summary>
        /// Returns the current wheel position as a 0-100 percentage of physical
        /// travel, where 0 = full lock in one direction, 50 = center, and
        /// 100 = full lock in the other. Unlike <see cref="GetCurrentAngleDegrees"/>
        /// this is independent of the base's reported max-angle, so it is valid
        /// as soon as the HID min/max range has been observed. Returns -1 when
        /// no HID device is connected or the range is unknown.
        /// </summary>
        public double GetSteeringPositionPercent()
        {
            if (!_data.IsHidConnected) return -1.0;
            int min = _data.SteeringAngleRawMin;
            int max = _data.SteeringAngleRawMax;
            int range = max - min;
            if (range <= 0) return -1.0;
            int raw = _data.SteeringAngleRaw;
            double pct = ((raw - min) / (double)range) * 100.0;
            if (pct < 0) pct = 0;
            if (pct > 100) pct = 100;
            return pct;
        }

        private void Run()
        {
            // Moza HID paths the reader skips by design (PID not read, or no
            // tracked usage). Never re-walked while they stay plugged in.
            var ignoredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!_stop)
            {
                // Device I/O held: the wait below already closed every stream.
                if (DeviceIoGate.IsHeld)
                {
                    _data.IsHidConnected = false;
                    _data.IsStalksConnected = false;
                    _data.IsAb9HidConnected = false;
                    _data.Fcs.IsHidConnected = false;
                    SleepInterruptible(500);
                    continue;
                }

                var devices = FindMozaDevices(ignoredPaths);
                _data.IsStalksConnected = devices.Any(d => d.Item3 == MozaHidClass.Stalks);
                _data.IsAb9HidConnected = false;
                _data.Fcs.IsHidConnected = false;
                if (devices.Count == 0)
                {
                    _data.IsHidConnected = false;
                    SleepInterruptible(2000);
                    continue;
                }

                var threads = new List<Thread>();
                var openPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // Devices that refused to open, retried directly by the hot-plug scan.
                var failedOpens = new Dictionary<string, (HidDevice device, Dictionary<uint, (int min, int max)> usages, MozaHidClass kind, string identity)>(StringComparer.OrdinalIgnoreCase);
                int openCount = 0;

                // Open one device on its own reader thread; false when it refused
                // to open (left in failedOpens for the hot-plug scan to retry).
                bool TryStart((HidDevice device, Dictionary<uint, (int min, int max)> usages, MozaHidClass kind, string identity) d)
                {
                    var (device, usages, deviceClass, identity) = d;
                    string path = DevicePathOf(device);
                    if (DeviceIoGate.IsHeld) return false;
                    if (!device.TryOpen(out HidStream stream))
                    {
                        failedOpens[path] = d;
                        MozaLog.DebugIfChanged($"hid-open-{path}",
                            $"[AZOM] HID PID {device.ProductID:X4} refused to open; retrying");
                        return false;
                    }
                    failedOpens.Remove(path);
                    try
                    {
                        openCount++;
                        // Register so Dispose() can force-close on shutdown.
                        TrackStream(stream, (ushort)device.ProductID);
                        openPaths.Add(path);
                        if (deviceClass == MozaHidClass.Stalks) _data.IsStalksConnected = true;
                        if (deviceClass == MozaHidClass.Ab9) _data.IsAb9HidConnected = true;
                        if (deviceClass == MozaHidClass.Fcs) _data.Fcs.IsHidConnected = true;

                        bool isHandbrake = MozaUsbIds.IsHandbrakePid((ushort)device.ProductID);
                        string idCapture = identity;
                        MozaHidClass classCapture = deviceClass;
                        // ReadDevice owns `stream` and disposes it before returning.
                        var t = new Thread(() => ReadDevice(device, stream, usages, isHandbrake, classCapture, idCapture))
                        {
                            IsBackground = true,
                            Name = $"MozaHid_{device.ProductID:X4}",
                        };
                        threads.Add(t);
                        t.Start();
                        return true;
                    }
                    catch
                    {
                        UntrackStream(stream);
                        try { stream.Dispose(); } catch { }
                        throw;
                    }
                }

                try
                {
                    foreach (var d in devices) TryStart(d);

                    if (openCount > 0)
                        _data.IsHidConnected = true;

                    // Wait until we're stopping, or ANY device thread exits.
                    // With multiple Moza HID devices (e.g. a wheelbase + Universal
                    // Hub) one device's stream dropping MUST trigger a full
                    // re-enumerate so that device gets reopened. Waiting for ALL
                    // threads instead would park on the still-live sibling forever
                    // and freeze the dead device's values permanently — the base's
                    // HID thread (the only one carrying the steering X axis) dies,
                    // the hub thread keeps the reader alive, and Moza.SteeringAngle
                    // stays stuck at its last value while pedals/handbrake (hub)
                    // keep updating. Single-device setups always recovered because
                    // the lone thread dying ended the wait and re-enumerated.
                    //
                    // The reverse case is a device that (re)appears while its
                    // siblings stay up: an mBooster comes back ~5 s after the
                    // calibration soft-reboot that ended the previous wait, the
                    // re-enumerate in between finds only the base, and nothing
                    // ends the new wait — so it stayed unopened until a SimHub
                    // restart (bug 01MCT5T0: pedal positions dead, the brake row
                    // gone). Retry refused opens, then descriptor-walk only Moza
                    // HID paths that are neither open, ignored nor pending retry.
                    int sinceScanMs = 0;
                    while (!_stop && !DeviceIoGate.IsHeld && threads.Count > 0 && threads.All(t => t.IsAlive))
                    {
                        SleepInterruptible(250);
                        sinceScanMs += 250;
                        if (sinceScanMs < HotplugScanIntervalMs) continue;
                        sinceScanMs = 0;
                        var present = MozaHidPaths();
                        if (present == null) continue;
                        bool added = false;
                        foreach (var path in failedOpens.Keys.ToList())
                        {
                            if (!present.Contains(path)) { failedOpens.Remove(path); continue; }
                            if (TryStart(failedOpens[path])) added = true;
                        }
                        bool unknown = present.Any(p => !openPaths.Contains(p)
                            && !ignoredPaths.Contains(p) && !failedOpens.ContainsKey(p));
                        if (unknown)
                        {
                            foreach (var d in FindMozaDevices(ignoredPaths,
                                         p => openPaths.Contains(p) || failedOpens.ContainsKey(p)))
                                if (TryStart(d)) added = true;
                        }
                        if (added) _data.IsHidConnected = true;
                    }
                }
                catch (Exception ex)
                {
                    MozaLog.Debug($"[AZOM] HID error: {ex.Message}");
                }
                finally
                {
                    // A device dropped (or we're shutting down, or the body threw):
                    // force every still-open stream closed so the surviving
                    // ReadDevice threads unblock from their read wait and exit
                    // (same mechanism as Dispose), then join them all so each
                    // disposes its own stream before we re-enumerate from the top.
                    HidStream[] snapshot;
                    lock (_streamsLock) snapshot = _liveStreams.ToArray();
                    foreach (var s in snapshot)
                    {
                        try { s.Close(); } catch { }
                    }
                    foreach (var t in threads)
                        try { t.Join(1000); } catch { }
                }

                _data.IsHidConnected = false;
                _data.IsAb9HidConnected = false;
                _data.Fcs.IsHidConnected = false;
                SleepInterruptible(1000);
            }
        }

        private const int HotplugScanIntervalMs = 2000;

        private static string DevicePathOf(HidDevice dev)
        {
            try { return dev.DevicePath ?? ""; } catch { return ""; }
        }

        /// <summary>Paths of every Moza-VID HID device currently present, or null
        /// when enumeration failed. Path check only: no descriptor walk, no log
        /// lines, cheap enough to poll.</summary>
        private static HashSet<string>? MozaHidPaths()
        {
            try
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dev in DeviceList.Local.GetHidDevices())
                    if (dev.VendorID == MozaPortDiscovery.MozaVid) paths.Add(DevicePathOf(dev));
                return paths;
            }
            catch { return null; }
        }

        /// <summary>
        /// Finds all Moza HID devices by VID 0x346E, then categorizes by PID
        /// via <see cref="MozaUsbIds"/>: wheelbase / pedals / handbrake / hub are
        /// treated as <see cref="MozaHidClass.Standard"/>; mBooster (PID 0x0008)
        /// is tagged with <see cref="MozaHidClass.MBooster"/> + a stable identity
        /// extracted from <see cref="HidDevice.DevicePath"/> so the registry
        /// can pair the HID device with its serial-port sibling. The AB9 / AB6 is
        /// <see cref="MozaHidClass.Ab9"/> (gear buttons only); passive shifter
        /// PIDs are skipped. Unknown Moza PIDs are admitted
        /// optimistically so future hardware works without a code change.
        ///
        /// VID-based matching replaces an earlier friendly-name regex, which
        /// only worked on Linux: HidSharp's <c>GetFriendlyName()</c> returns the
        /// kernel HID name there (e.g. "Gudsen MOZA R9 Ultra Base") but the
        /// generic SetupAPI device description on Windows ("HID-compliant game
        /// controller"), so no regex pattern matched and the steering / pedal /
        /// handbrake bars stayed blank.
        /// </summary>
        /// <summary>Whether the reader consumes this PID's HID (unknown PIDs
        /// admitted for forward-compat; passive shifter / dashboard skipped).</summary>
        internal static bool ReadsPid(ushort pid)
        {
            switch (MozaUsbIds.Categorize(pid))
            {
                case MozaDeviceCategory.Ab9:
                case MozaDeviceCategory.Wheelbase:
                case MozaDeviceCategory.Pedals:
                case MozaDeviceCategory.PedalHaptics:
                case MozaDeviceCategory.Handbrake:
                case MozaDeviceCategory.Hub:
                case MozaDeviceCategory.Stalks:
                case MozaDeviceCategory.MBooster:
                case MozaDeviceCategory.Fcs:
                case MozaDeviceCategory.Unknown:
                    return true;
                default:
                    return false;
            }
        }

        /// <param name="ignoredPaths">Paths skipped by design: not walked, and
        /// updated in place (new skips added, unplugged paths dropped).</param>
        /// <param name="skip">Further paths not to walk (already open / pending retry).</param>
        private static List<(HidDevice device, Dictionary<uint, (int min, int max)> usages, MozaHidClass kind, string identity)> FindMozaDevices(
            HashSet<string> ignoredPaths, Func<string, bool>? skip = null)
        {
            var result = new List<(HidDevice, Dictionary<uint, (int, int)>, MozaHidClass, string)>();
            List<HidDevice> allDevices;
            try
            {
                allDevices = DeviceList.Local.GetHidDevices().ToList();
            }
            catch { return result; }

            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dev in allDevices)
            {
                try
                {
                    if (dev.VendorID != MozaPortDiscovery.MozaVid) continue;
                    string devPath = DevicePathOf(dev);
                    present.Add(devPath);
                    if (ignoredPaths.Contains(devPath)) continue;
                    if (skip != null && skip(devPath)) continue;

                    ushort pid = (ushort)dev.ProductID;
                    if (!ReadsPid(pid)) { ignoredPaths.Add(devPath); continue; }
                    var category = MozaUsbIds.Categorize(pid);
                    bool isMBooster = category == MozaDeviceCategory.MBooster;
                    bool isAb9 = category == MozaDeviceCategory.Ab9;

                    var usages = new Dictionary<uint, (int min, int max)>();
                    // Usages the filter below rejects, logged so a support bundle
                    // shows axes the plugin ignored (e.g. Wine renaming an axis to
                    // a Simulation-page usage) instead of just omitting them.
                    var dropped = new HashSet<uint>();
                    void Consider(uint usage, int min, int max)
                    {
                        // For mBooster we want EVERY GenericDesktop axis
                        // (page 0x0001, usages 0x30..0x37) — the doc
                        // doesn't pin a specific axis, so we accept the
                        // first one that streams data at runtime.
                        bool isAxis = (usage >> 16) == 0x0001 && (usage & 0xFFFF) >= 0x30 && (usage & 0xFFFF) <= 0x37;
                        bool isButton = (usage >> 16) == 0x0009;
                        // The AB9's X axis would otherwise land on the steering angle.
                        bool tracked = !isAb9 && Array.IndexOf(TrackedUsages, usage) >= 0;
                        if (tracked || isButton || (isMBooster && isAxis))
                            usages[usage] = (min, max);
                        else
                            dropped.Add(usage);
                    }

                    using (var layout = HidInputLayout.Open(dev.DevicePath ?? ""))
                    {
                        foreach (var v in layout.Values)
                            Consider(v.FullUsage, v.LogicalMin, v.LogicalMax);
                        foreach (var b in layout.Buttons)
                            for (int u = b.UsageMin; u <= b.UsageMax; u++)
                                Consider(((uint)b.UsagePage << 16) | (uint)u, 0, 1);
                    }
                    if (dropped.Count > 0)
                        MozaLog.Debug(
                            $"[AZOM] HID descriptor PID {pid:X4}: {dropped.Count} untracked usage(s): " +
                            string.Join(", ", dropped.OrderBy(u => u).Take(24).Select(u => $"0x{u:X8}")));
                    if (usages.Count > 0)
                    {
                        var kind = isMBooster ? MozaHidClass.MBooster
                                 : category == MozaDeviceCategory.Pedals
                                   || category == MozaDeviceCategory.PedalHaptics ? MozaHidClass.Pedals
                                 : category == MozaDeviceCategory.Stalks ? MozaHidClass.Stalks
                                 : isAb9 ? MozaHidClass.Ab9
                                 : category == MozaDeviceCategory.Fcs ? MozaHidClass.Fcs
                                 : MozaHidClass.Standard;
                        string identity = isMBooster ? ExtractUsbParentInstance(dev) : "";
                        if (isMBooster)
                        {
                            // Diagnostic for the HID/CDC identity-reconciliation gap
                            // (docs/protocol/devices/mbooster.md) — logs the raw
                            // DevicePath alongside the extracted identity so a
                            // mismatch against the CDC InstanceId can be read
                            // straight out of a support-bundle export.
                            string path = "", hidSerial = "";
                            try { path = dev.DevicePath ?? ""; } catch { }
                            // USB iSerialNumber (present on the mBooster — descriptor
                            // index 3, capture-confirmed). If HidSharp surfaces it,
                            // it's a per-unit key that matches across the HID + CDC
                            // interfaces — a candidate HID↔CDC pairing token (Stage 4).
                            try { hidSerial = dev.GetSerialNumber() ?? ""; } catch { }
                            MozaLog.Debug($"[AZOM/mBooster] HID identity extracted: '{identity}' serial='{MozaLog.RedactId(hidSerial)}' from path '{path}'");
                        }
                        result.Add((dev, usages, kind, identity));
                    }
                    else
                    {
                        ignoredPaths.Add(devPath);
                    }
                }
                catch (Exception ex)
                {
                    string pid = "?";
                    try { pid = dev.ProductID.ToString("X4"); } catch { }
                    MozaLog.DebugIfChanged($"hid-find-{pid}",
                        $"[AZOM] HID PID {pid} skipped: {ex.GetType().Name}: {ex.Message}");
                }
            }

            ignoredPaths.RemoveWhere(p => !present.Contains(p));
            return result;
        }

        /// <summary>
        /// Extract the USB parent device instance segment from a HID device path.
        /// Windows HID device paths look like
        /// <c>\\?\HID#VID_346E&amp;PID_0008&amp;MI_02#a&amp;399b951f&amp;0&amp;0002#{4d1e55b2-...}</c>;
        /// the parent USB device's instance ID is the second '#'-delimited
        /// segment. Mirroring the registry walk in <see cref="MozaPortDiscovery"/>
        /// lets the registry's CDC port match against the HID device.
        ///
        /// Falls back to the full device path if the format doesn't match —
        /// the registry tolerates non-canonical identities (it's still
        /// deterministic per-physical-device, just less collision-tolerant
        /// across replug-to-different-USB-port).
        /// </summary>
        internal static string ExtractUsbParentInstance(HidDevice dev)
        {
            string path = "";
            try { path = dev.DevicePath ?? ""; } catch { }
            if (string.IsNullOrEmpty(path)) return "hid:unknown";

            // Split on '#'. Expect: [\\?\HID, VID_..., parent-instance, {GUID}]
            var parts = path.Split('#');
            if (parts.Length >= 3 && !string.IsNullOrEmpty(parts[2]))
                return parts[2];
            return path;
        }

        private void ReadDevice(HidDevice device, HidStream stream, Dictionary<uint, (int min, int max)> usages, bool isHandbrake, MozaHidClass kind = MozaHidClass.Standard, string identity = "")
        {
            // Every exit path must de-register + dispose the stream: Run() re-enumerates
            // as soon as this thread ends, and a stream left in _liveStreams is one more
            // dead entry per pass.
            bool released = false;
            void Release()
            {
                if (released) return;
                released = true;
                UntrackStream(stream);
                try { stream.Dispose(); } catch { }
            }
            try
            {
                using (var layout = HidInputLayout.Open(device.DevicePath ?? ""))
                {
                    // Tracked axes, and the button runs (page 0x09) grouped per
                    // collection + report: HidP_GetUsages returns every pressed
                    // usage of a page in one call, so one query per group.
                    var fields = layout.Values.Where(v => usages.ContainsKey(v.FullUsage)).ToArray();
                    var buttonGroups = layout.Buttons
                        .Where(b => b.UsagePage == 0x0009)
                        .GroupBy(b => (b.LinkCollection, b.ReportId))
                        .Select(g => new ButtonGroup(g.First(), g.SelectMany(b => Enumerable.Range(b.UsageMin, b.UsageMax - b.UsageMin + 1))
                                                              .Select(u => (ushort)u)
                                                              .Where(u => usages.ContainsKey(0x00090000u | u))))
                        .Where(g => g.Usages.Length > 0)
                        .ToArray();

                    // Throttle/brake/clutch fields, gated by PedalAxesSource.
                    ushort devicePid = (ushort)device.ProductID;
                    bool IsPedalUsage(uint u) =>
                        kind == MozaHidClass.Pedals ? (u == UsageRx || u == UsageRy || u == UsageRz)
                        : kind == MozaHidClass.Standard
                          && (u == UsageZ || u == UsageRz || u == UsageSlider || u == UsageSimThr);
                    var pedalField = new bool[fields.Length];
                    bool anyPedalField = false;
                    for (int i = 0; i < fields.Length; i++)
                        anyPedalField |= pedalField[i] = IsPedalUsage(fields[i].FullUsage);
                    bool? pedalSource = null;
                    bool wasPedalOwner = false;

                    if (fields.Length == 0 && buttonGroups.Length == 0)
                    {
                        if (kind == MozaHidClass.MBooster)
                            MozaLog.Warn($"[AZOM/mBooster] {identity}: no input field carries a tracked usage — HID read never started for this device.");
                        return;
                    }

                    // Cache steering axis range if this device has it
                    if (kind == MozaHidClass.Standard && usages.ContainsKey(UsageX))
                    {
                        _data.SteeringAngleRawMin = usages[UsageX].min;
                        _data.SteeringAngleRawMax = usages[UsageX].max;
                    }

                    // Diagnostic-only counters for the mBooster HID pipeline —
                    // every step here (report decode failure, no changed usages,
                    // an untracked usage firing) previously failed completely
                    // silently, which made a stuck-at-zero position bar
                    // impossible to root-cause from logs alone.
                    long mbReceivedCount = 0;
                    long mbParseFailCount = 0;
                    long mbChangeCount = 0;

                    // Stable axis order for an mBooster chain host: sort this
                    // device's GenericDesktop axis usages (0x30..0x37) ascending and
                    // map each to an index. Axis 0 = the master unit, 1 = 2nd
                    // chained device, etc. (the "deterministic order" the registry
                    // routes on). Computed once per device open.
                    Dictionary<uint, int>? mBoosterAxisIndex = null;
                    string mBoosterContainerId = "";
                    if (kind == MozaHidClass.MBooster)
                    {
                        var axisUsages = usages.Keys
                            .Where(u => (u >> 16) == 0x0001 && (u & 0xFFFF) >= 0x30 && (u & 0xFFFF) <= 0x37)
                            .OrderBy(u => u)
                            .ToList();
                        mBoosterAxisIndex = new Dictionary<uint, int>(axisUsages.Count);
                        for (int ai = 0; ai < axisUsages.Count; ai++)
                            mBoosterAxisIndex[axisUsages[ai]] = ai;
                        // Container ID (same across this device's HID + CDC interfaces)
                        // so the registry can pair this axis stream to its CDC lane.
                        try { mBoosterContainerId = MozaPortDiscovery.Instance.GetHidContainerId(device.DevicePath ?? ""); }
                        catch { }
                        if (mBoosterContainerId.Length == 0)
                        {
                            // No Container ID: Wine has no Enum\HID registry at all,
                            // and some Windows driver stacks omit the value. The USB
                            // serial is the same on both interfaces of one device and
                            // is what the sysfs source publishes as the CDC-side
                            // ContainerId, so it pairs them. On Windows this is a
                            // harmless no-op — a serial never matches a Container GUID.
                            try { mBoosterContainerId = device.GetSerialNumber() ?? ""; }
                            catch { }
                        }
                        MozaLog.Debug($"[AZOM/mBooster] {identity}: {axisUsages.Count} axis/axes " +
                            $"[{string.Join(", ", axisUsages.Select(u => $"0x{u & 0xFFFF:X2}"))}] container='{mBoosterContainerId}'");
                    }

                    // Routes one changed usage value into MozaData / the events.
                    void Dispatch(uint usage, int logical)
                    {
                        if (kind == MozaHidClass.MBooster)
                        {
                            long n = System.Threading.Interlocked.Increment(ref mbChangeCount);
                            if (n <= 20 || n % 200 == 0)
                                MozaLog.Debug(
                                    $"[AZOM/mBooster] {identity}: changed usage 0x{usage:X8} " +
                                    $"raw={logical} tracked={usages.ContainsKey(usage)}");
                        }

                        if (usage == 0 || !usages.TryGetValue(usage, out var range)) return;

                        if (kind == MozaHidClass.Fcs)
                        {
                            var fcs = _data.Fcs;
                            if ((usage >> 16) == 0x0009)
                            {
                                int bi = (int)(usage & 0xFFFF) - 1;
                                if (bi >= 0 && bi < MozaData.FcsState.MaxButtons)
                                {
                                    fcs.ButtonStates[bi] = logical != 0;
                                    if (bi >= fcs.ButtonCount) fcs.ButtonCount = bi + 1;
                                }
                                return;
                            }
                            int ai = FcsAxisIndex(usage);
                            if (ai >= 0 && range.max > range.min)
                                fcs.AxisPct[ai] = NormalizePct(logical, range.min, range.max);
                            return;
                        }

                        if (usage == UsageX)
                        {
                            _data.SteeringAngleRaw = logical;
                        }
                        else if ((usage >> 16) == 0x0009)
                        {
                            // mBooster Pedals don't share the wheel button surface
                            // — never route their button reports into the wheel's
                            // button-state table or the handbrake's pressed flag.
                            if (kind == MozaHidClass.MBooster) return;

                            bool pressed = logical != 0;

                            // MOZA Stalks buttons ride their own surface so they
                            // never collide with wheel button indices — route to
                            // StalksButtonStates and raise an edge event on change.
                            if (kind == MozaHidClass.Stalks)
                            {
                                int stalkIndex = (int)(usage & 0xFFFF) - 1;
                                if (stalkIndex >= 0 && stalkIndex < MozaData.MaxStalksButtons)
                                {
                                    if (_data.StalksButtonStates[stalkIndex] != pressed)
                                    {
                                        _data.StalksButtonStates[stalkIndex] = pressed;
                                        if (stalkIndex >= _data.StalksButtonCount)
                                            _data.StalksButtonCount = stalkIndex + 1;
                                        try { StalksButtonChanged?.Invoke(stalkIndex, pressed); } catch { }
                                    }
                                }
                                return;
                            }

                            if (kind == MozaHidClass.Ab9)
                            {
                                int ab9Index = (int)(usage & 0xFFFF) - 1;
                                if (ab9Index >= 0 && ab9Index < MozaData.MaxAb9Buttons)
                                    _data.Ab9ButtonStates[ab9Index] = pressed;
                                return;
                            }

                            if (isHandbrake)
                            {
                                _data.HandbrakeButtonPressed = pressed;
                            }
                            else
                            {
                                int buttonIndex = (int)(usage & 0xFFFF) - 1;
                                if (buttonIndex == 120)
                                {
                                    _data.HandbrakeButtonPressed = pressed;
                                }
                                else if (buttonIndex >= 0 && buttonIndex < MozaData.MaxButtons)
                                {
                                    _data.ButtonStates[buttonIndex] = pressed;
                                    if (buttonIndex >= _data.ButtonCount)
                                        _data.ButtonCount = buttonIndex + 1;
                                }
                            }
                        }
                        else
                        {
                            if (range.max > range.min)
                            {
                                if (kind == MozaHidClass.MBooster)
                                {
                                    // mBooster axes route via the registry — never directly into
                                    // MozaData. A chain host reports EVERY hosted pedal as its own
                                    // GenericDesktop axis on one report, so we emit ALL of them
                                    // (each tagged with its stable index) rather than only the
                                    // first; the registry routes each axis to throttle/brake/clutch
                                    // by its per-axis role and merges across lanes first-wins.
                                    double normalized01 = (logical - range.min) / (double)(range.max - range.min);
                                    if (normalized01 < 0) normalized01 = 0;
                                    if (normalized01 > 1) normalized01 = 1;
                                    int axisIndex = (mBoosterAxisIndex != null && mBoosterAxisIndex.TryGetValue(usage, out var ai)) ? ai : 0;
                                    try { MBoosterAxisChanged?.Invoke(identity, mBoosterContainerId, axisIndex, normalized01); }
                                    catch (Exception ex) { MozaLog.Debug($"[AZOM] mBooster axis handler: {ex.Message}"); }
                                    return;
                                }

                                if (pedalSource == false && IsPedalUsage(usage)) return;

                                int pct = NormalizePct(logical, range.min, range.max);
                                // Keep the HID fraction for the pedal legend on standalone
                                // pedals and mBooster units connected through a base.
                                int tenths = (int)Math.Round(Math.Max(0.0, Math.Min(1.0,
                                    (logical - range.min) / (double)(range.max - range.min))) * 1000.0);

                                if (kind == MozaHidClass.Pedals)
                                {
                                    // Standalone pedal HID exposes only Rx/Ry/Rz; these
                                    // are throttle/brake/clutch (NOT paddles), confirmed
                                    // on CRP2 hardware (axis order matches the base's
                                    // throttle<brake<clutch usage ordering).
                                    switch (usage)
                                    {
                                        case UsageRx: _data.ThrottleHidTenths = tenths; _data.ThrottlePosition = pct; break;
                                        case UsageRy: _data.BrakeHidTenths = tenths; _data.BrakePosition = pct; break;
                                        case UsageRz: _data.ClutchHidTenths = tenths; _data.ClutchPosition = pct; break;
                                    }
                                    return;
                                }

                                switch (usage)
                                {
                                    case UsageY:      _data.CombinedPaddlePosition = pct; break;
                                    case UsageZ:      _data.ThrottleHidTenths = tenths; _data.ThrottlePosition = pct; break;
                                    case UsageRx:     _data.RightPaddlePosition    = pct; break;
                                    case UsageRy:     _data.LeftPaddlePosition     = pct; break;
                                    case UsageRz:     _data.BrakeHidTenths = tenths; _data.BrakePosition = pct; break;
                                    case UsageSlider:
                                    case UsageSimThr: _data.ClutchHidTenths = tenths; _data.ClutchPosition = pct; break;
                                    case UsageDial:   _data.HandbrakePosition      = pct; break;
                                    case UsageSimRud: _data.HandbrakePosition      = pct; break;
                                }
                            }
                        }
                    }

                    // Last dispatched value per field / button; the first report
                    // dispatches everything so state from a previous open is overwritten.
                    var lastValues = new int[fields.Length];
                    var seenValues = new bool[fields.Length];
                    var pressedBuf = new ushort[Math.Max(1, layout.MaxPressed(0x0009))];
                    var buffer = new byte[layout.InputReportLength];
                    // Built once: a lambda in the read loop allocates per report.
                    Action<ushort, bool> onButton = (usage, pressed) => Dispatch(0x00090000u | usage, pressed ? 1 : 0);

                    stream.ReadTimeout = Timeout.Infinite;
                    MozaLog.Debug(
                        $"[AZOM] HID device opened: {device.GetFriendlyName()} " +
                        $"(VID {device.VendorID:X4} PID {device.ProductID:X4}, " +
                        $"usages: {string.Join(", ", usages.Keys.Select(u => $"0x{u:X8}"))})");

                    // Blocks until a report arrives; Dispose / the re-enumerate path
                    // close the stream, which throws out of Read and ends the loop.
                    while (!_stop)
                    {
                        int n = stream.Read(buffer, 0, buffer.Length);
                        if (n <= 0) continue;
                        if (n < buffer.Length) Array.Clear(buffer, n, buffer.Length - n);

                        try
                        {
                            if (kind == MozaHidClass.MBooster)
                            {
                                long r = System.Threading.Interlocked.Increment(ref mbReceivedCount);
                                if (r == 1 || r % 500 == 0)
                                    MozaLog.Debug($"[AZOM/mBooster] {identity}: Received report #{r}");
                            }

                            if (anyPedalField)
                            {
                                pedalSource = PedalAxesSource?.Invoke(devicePid);
                                bool isPedalOwner = pedalSource == true;
                                // Just became the owner: re-send the current positions,
                                // since another device may have written them meanwhile.
                                if (isPedalOwner && !wasPedalOwner)
                                    for (int i = 0; i < fields.Length; i++)
                                        if (pedalField[i]) seenValues[i] = false;
                                wasPedalOwner = isPedalOwner;
                            }

                            byte reportId = buffer[0];
                            for (int i = 0; i < fields.Length; i++)
                            {
                                if (fields[i].ReportId != reportId) continue;
                                if (!layout.TryGetValue(fields[i], buffer, out int value))
                                {
                                    if (kind == MozaHidClass.MBooster)
                                    {
                                        long f = System.Threading.Interlocked.Increment(ref mbParseFailCount);
                                        if (f == 1 || f % 500 == 0)
                                            MozaLog.Debug($"[AZOM/mBooster] {identity}: HidP_GetUsageValue failed #{f}");
                                    }
                                    continue;
                                }
                                if (seenValues[i] && lastValues[i] == value) continue;
                                seenValues[i] = true;
                                lastValues[i] = value;
                                Dispatch(fields[i].FullUsage, value);
                            }

                            foreach (var group in buttonGroups)
                            {
                                if (group.Field.ReportId != reportId) continue;
                                int count = layout.GetPressed(group.Field, buffer, pressedBuf);
                                if (count < 0) continue;
                                group.Apply(pressedBuf, count, onButton);
                            }
                        }
                        catch (Exception ex)
                        {
                            long e = System.Threading.Interlocked.Increment(ref _hidParseErrorCount);
                            // Log first, then every 1000th error to avoid spam.
                            if (e == 1 || e % 1000 == 0)
                                MozaLog.Debug($"[AZOM] HID parse error #{e}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // A closed stream on shutdown / re-enumerate is the normal exit.
                if (!_stop)
                    MozaLog.Debug($"[AZOM] HID device read error ({device.GetFriendlyName()}): {ex.Message}");
            }
            finally
            {
                Release();
            }
        }

        /// <summary>
        /// One page-0x09 button run (a link collection within one report) and
        /// the last state of each of its tracked buttons.
        /// </summary>
        private sealed class ButtonGroup
        {
            public readonly HidButtonField Field;
            public readonly ushort[] Usages;
            private readonly Dictionary<ushort, int> _index;
            private readonly bool[] _state;
            private readonly bool[] _now;
            private bool _seen;

            public ButtonGroup(HidButtonField field, IEnumerable<ushort> usages)
            {
                Field = field;
                Usages = usages.Distinct().OrderBy(u => u).ToArray();
                _index = new Dictionary<ushort, int>(Usages.Length);
                for (int i = 0; i < Usages.Length; i++) _index[Usages[i]] = i;
                _state = new bool[Usages.Length];
                _now = new bool[Usages.Length];
            }

            /// <summary>Calls <paramref name="changed"/> for every button whose state
            /// differs from the last report (all of them on the first).</summary>
            public void Apply(ushort[] pressed, int count, Action<ushort, bool> changed)
            {
                Array.Clear(_now, 0, _now.Length);
                for (int i = 0; i < count; i++)
                    if (_index.TryGetValue(pressed[i], out int idx)) _now[idx] = true;
                for (int i = 0; i < Usages.Length; i++)
                {
                    if (_seen && _state[i] == _now[i]) continue;
                    _state[i] = _now[i];
                    changed(Usages[i], _now[i]);
                }
                _seen = true;
            }
        }

        // FCS report order X, Y, Rx, Ry, Rz, Z = joystick X/Y, thumbstick X/Y,
        // throttle lever, twist (docs/protocol/devices/fcs.md § HID report).
        private static int FcsAxisIndex(uint usage)
        {
            switch (usage)
            {
                case UsageX:  return 0;
                case UsageY:  return 1;
                case UsageRx: return 2;
                case UsageRy: return 3;
                case UsageRz: return 4;
                case UsageZ:  return 5;
                default:      return -1;
            }
        }

        private static int NormalizePct(int raw, int min, int max)
        {
            double pct = (raw - min) / (double)(max - min) * 100.0;
            return Math.Max(0, Math.Min(100, (int)Math.Round(pct)));
        }

        private void SleepInterruptible(int ms)
        {
            int remaining = ms;
            while (remaining > 0 && !_stop)
            {
                int step = Math.Min(100, remaining);
                Thread.Sleep(step);
                remaining -= step;
            }
        }
    }
}
