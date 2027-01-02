using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Azom.Hardware;
using Azom.Sdk.Cbor;
using Azom.Sdk.PitHouseUdp.Handlers;

namespace Azom.Sdk.PitHouseUdp
{
    /// <summary>
    /// UDP listener for the second PitHouse-equivalent control protocol —
    /// plain CBOR datagrams (no CoAP wrapper) on a separate port from the
    /// SDK CoAP server. Used today by the RallySimFans launcher to set or
    /// read MOZA wheelbase steer lock; other wheel-config tools are
    /// expected to use the same surface for additional PacketIds.
    ///
    /// <para>
    /// Lifecycle mirrors <see cref="MozaSdkCoapServer"/>:
    /// <list type="number">
    ///   <item><see cref="Start"/> binds a <see cref="UdpClient"/> to
    ///   <c>127.0.0.1:</c><see cref="ControlPort"/> and spawns a single
    ///   receive thread.</item>
    ///   <item>Each datagram is decoded as CBOR, validated as a
    ///   <c>{Head, Payload}</c> envelope, and dispatched to the handler
    ///   registered for the packet's <c>Head.PacketId</c>.</item>
    ///   <item><see cref="Stop"/> closes the socket and joins the
    ///   receive thread with a 1 s timeout.</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// Started and stopped alongside <see cref="MozaSdkCoapServer"/> from
    /// <c>AzomPlugin.Init</c>; the two together form the PitHouse-stub
    /// surface third-party tools talk to.
    /// </para>
    /// </summary>
    public sealed class MozaControlUdpServer : LoopbackUdpServer
    {
        /// <summary>
        /// PitHouse UDP control-port — protocol-fixed at 40288. PitHouse
        /// persists the value to <c>%USERPROFILE%\Documents\Moza Pit
        /// House\settings.ini</c> <c>[Application] udpPort</c> and
        /// third-party clients (RallySimFans confirmed) read that file
        /// to discover it. Allowing a SimHub user to pick a different
        /// port just guarantees those clients can't reach us, so it is
        /// not exposed as a setting.
        /// </summary>
        public const int ControlPort = 40288;

        private readonly Dictionary<int, IPitHousePacketHandler> _handlers
            = new Dictionary<int, IPitHousePacketHandler>();


        // Throttle "unknown PacketId" warnings so a misbehaving client
        // can't flood the log. Sample 1-in-N per distinct PacketId.
        private const int UnknownLogEvery = 60;
        // Keyed by a wire-supplied id — bounded so a client spraying distinct
        // PacketIds can't grow the table.
        private const int MaxUnknownIds = 64;
        private readonly Dictionary<int, int> _unknownCounters = new Dictionary<int, int>();

        /// <summary>
        /// Build a server with the standard PitHouse handler set
        /// (PacketId 3 = SteerLock write, PacketId 4 = SteerLock read).
        /// Additional handlers can be registered via
        /// <see cref="RegisterHandler"/> before <see cref="Start"/>.
        /// </summary>
        /// <param name="data">Live device-state model. Read handlers query
        ///   this for current values.</param>
        /// <param name="hardware">Hardware applier — write handlers route
        ///   through it to reach the wheelbase.</param>
        internal MozaControlUdpServer(MozaData data, HardwareApplier hardware)
            : base(ControlPort, "[PitHouseUdp]", "control server", "MozaControlUdpServer")
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (hardware == null) throw new ArgumentNullException(nameof(hardware));

            RegisterHandler(new SteerLockWriteHandler(hardware));
            RegisterHandler(new SteerLockReadHandler(data));
        }

        /// <summary>
        /// Register a handler for a PacketId before <see cref="Start"/>.
        /// Replaces any existing handler for the same PacketId; the last
        /// registration wins so tests / experiments can override the
        /// default handlers. Internal because
        /// <see cref="IPitHousePacketHandler"/> is internal — the
        /// constructor takes the standard set; external callers don't
        /// need to add their own.
        /// </summary>
        internal void RegisterHandler(IPitHousePacketHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _handlers[handler.PacketId] = handler;
        }

        private protected override string ListeningDetail => $" ({_handlers.Count} handler(s))";

        // No reply when a handler throws: RSF treats absence of a reply as "read
        // failed", the closest signal the client has.
        private protected override void HandleDatagram(UdpClient udp, IPEndPoint remote, byte[] datagram)
        {
            var sw = Stopwatch.StartNew();

            PitHousePacket packet;
            try
            {
                packet = DecodePacket(datagram);
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[PitHouseUdp] CBOR parse failed from {remote}: {ex.Message}");
                return;
            }

            if (!_handlers.TryGetValue(packet.PacketId, out var handler))
            {
                LogUnknownPacketId(packet.PacketId, remote);
                return;
            }

            var ctx = new PitHouseReplyContext(remote, packet.ReplyPort, udp);
            try
            {
                handler.Handle(packet, ctx);
                // Handled requests are low-rate (PitHouse control ops), so log
                // every one — this is the only record now that the UI list is
                // gone, and it rides the ring buffer into the bundle.
                string summary = ctx.Summary ?? string.Empty;
                MozaLog.Info(string.Format(
                    CultureInfo.InvariantCulture,
                    "[PitHouseUdp] PacketId {0} {1}{2} ({3}ms)",
                    packet.PacketId, handler.Name,
                    summary.Length == 0 ? string.Empty : " " + summary,
                    sw.ElapsedMilliseconds));
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[PitHouseUdp] handler {handler.Name} threw: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Decode a CBOR datagram into a <see cref="PitHousePacket"/>.
        /// Validates the envelope shape (top-level map with a "Head"
        /// sub-map containing at least <c>PacketId</c>) but leaves the
        /// payload as the raw object the reader produced so handlers
        /// validate their own expected shape.
        /// </summary>
        internal static PitHousePacket DecodePacket(byte[] datagram)
        {
            object root = CborReader.ReadItem(datagram);
            if (root is not Dictionary<string, object> rootMap)
                throw new InvalidOperationException($"top level is {root?.GetType().Name ?? "null"}, expected map");
            if (!rootMap.TryGetValue("Head", out var headObj) || headObj is not Dictionary<string, object> headMap)
                throw new InvalidOperationException("missing or malformed 'Head' map");
            if (!headMap.TryGetValue("PacketId", out var pidObj))
                throw new InvalidOperationException("missing 'Head.PacketId'");

            int packetId = pidObj switch
            {
                int i => i,
                uint u when u <= int.MaxValue => (int)u,
                ulong ul when ul <= int.MaxValue => (int)ul,
                _ => throw new InvalidOperationException($"'Head.PacketId' has unsupported type {pidObj?.GetType().Name ?? "null"}"),
            };

            int? replyPort = null;
            if (headMap.TryGetValue("ReplyPort", out var portObj))
            {
                replyPort = portObj switch
                {
                    int i when i >= 0 && i <= 65535 => i,
                    uint u when u <= 65535 => (int)u,
                    ulong ul when ul <= 65535 => (int)ul,
                    _ => null,
                };
            }

            rootMap.TryGetValue("Payload", out var payload);
            return new PitHousePacket(packetId, replyPort, payload);
        }

        private void LogUnknownPacketId(int packetId, IPEndPoint remote)
        {
            int n;
            lock (_unknownCounters)
            {
                if (!_unknownCounters.TryGetValue(packetId, out n))
                {
                    if (_unknownCounters.Count >= MaxUnknownIds) _unknownCounters.Clear();
                    n = 0;
                }
                n++;
                _unknownCounters[packetId] = n;
            }
            if ((n % UnknownLogEvery) != 1) return;
            MozaLog.Debug($"[PitHouseUdp] unknown PacketId {packetId} from {remote} (sample 1/{UnknownLogEvery})");
        }
    }
}
