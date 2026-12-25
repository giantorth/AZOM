using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Azom.Hardware;
using Azom.Sdk.Coap;

namespace Azom.Sdk
{
    /// <summary>
    /// UDP listener that ties the foundation CoAP wire codec, resource
    /// registry, and observe-registry together into a runnable server. This
    /// is Stream 7 of the third-party SDK emulation feature; it owns no
    /// resource handlers of its own — every URI is dispatched into
    /// <see cref="CoapResourceRegistry"/> populated by
    /// <see cref="ResourceBindings.RegisterAll"/>.
    ///
    /// Lifecycle:
    /// <list type="number">
    ///   <item><see cref="Start"/> binds a <see cref="UdpClient"/> to
    ///   <c>127.0.0.1:</c><see cref="CoapPort"/> (loopback only) and spawns a
    ///   single receive thread.</item>
    ///   <item>Receive loop parses each datagram, resolves the URI via the
    ///   registry, dispatches to a handler, encodes the response, and ships
    ///   it back to the source endpoint. CoAP CON pings (Code=0, Type=CON)
    ///   short-circuit to an RST reply.</item>
    ///   <item><see cref="Stop"/> closes the socket (which unblocks
    ///   <see cref="UdpClient.Receive"/>) and joins the thread with a 1 s
    ///   timeout.</item>
    /// </list>
    ///
    /// Per-request rows go to <see cref="MozaLog"/> (liveness/noisy URIs
    /// sampled) so they land in the ring buffer the diagnostics bundle carries.
    /// </summary>
    public sealed class MozaSdkCoapServer : LoopbackUdpServer
    {
        /// <summary>
        /// CoAP listener port — hardcoded as `mov dx, 0x9D4A` in MOZA_SDK.dll
        /// (both the official 1.0.1.8 build and iRacing's customized variant).
        /// The SDK does not discover the port; binding anywhere else means
        /// every consumer that links the vendor DLL is silently unable to
        /// reach our handlers. Not exposed as a setting for that reason.
        /// </summary>
        public const int CoapPort = 40266;

        private readonly DeviceCatalog _catalog;
        private readonly CoapResourceRegistry _registry;
        private readonly ObserveRegistry _observers = new ObserveRegistry();



        // Per-URI sampling counters for noisy resources (Feedforward etc.);
        // the only log of these requests (handlers don't log them).
        private const int NoisySampleEvery = 60;
        private static readonly HashSet<string> NoisyUriTrailingSegments = new HashSet<string>(StringComparer.Ordinal)
        {
            "Feedforward",
            "HighFrequencyTorque",
        };
        private readonly Dictionary<string, int> _noisyCounters = new Dictionary<string, int>(StringComparer.Ordinal);

        // iRacing POSTs /MOZARacing/SdkState as a near-continuous liveness probe
        // (intentional 4.04 — see SdkStateResource). Treat it as a ping: log the
        // first occurrence as proof the SDK client connected, then keep only a
        // sparse heartbeat so substantive requests stay visible in the log.
        private const int LivenessSampleEvery = 300;
        private static readonly HashSet<string> LivenessUriTrailingSegments = new HashSet<string>(StringComparer.Ordinal)
        {
            "SdkState",
        };

        /// <summary>
        /// Build a server bound to the fixed <see cref="CoapPort"/>.
        /// All handlers are registered up-front — no late binding.
        /// </summary>
        /// <param name="data">Live device-state model. Resource handlers read from
        ///   this for GET responses and write through <paramref name="hw"/> for POSTs.</param>
        /// <param name="hw">Hardware applier used by POST handlers to push values
        ///   onto the wheelbase / dash / pedals / etc.</param>
        /// <remarks>
        /// Constructor is internal because <see cref="HardwareApplier"/> is an
        /// internal type; the public read-only <see cref="Status"/> remains
        /// accessible to external callers via <see cref="AzomPlugin.SdkServer"/>.
        /// </remarks>
        internal MozaSdkCoapServer(MozaData data, HardwareApplier hw)
            : base(CoapPort, "[Sdk]", "CoAP server", "MozaSdkCoapServer")
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (hw == null) throw new ArgumentNullException(nameof(hw));

            _catalog = new DeviceCatalog(data);
            _registry = new CoapResourceRegistry(_catalog);
            ResourceBindings.RegisterAll(_registry, _catalog, data, hw);
        }

        private protected override void OnStopped() => _observers.Clear();

        // Best-effort 5.00 when the datagram parsed enough to give a MID/Token; the
        // client retransmits if it needed the response.
        private protected override void OnHandlerFailed(UdpClient udp, IPEndPoint remote, byte[] datagram)
            => TrySendInternalErrorFallback(udp, remote, datagram);

        private protected override void HandleDatagram(UdpClient udp, IPEndPoint remote, byte[] datagram)
        {
            var sw = Stopwatch.StartNew();

            CoapMessage request;
            try
            {
                request = CoapMessage.Decode(datagram);
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[Sdk] CoAP parse failed from {remote}: {ex.Message}");
                return;
            }

            // Anything that is not a CON/NON request (empty message, response
            // code, ACK/RST type) is never answered with a response (RFC 7252
            // §4.2/§4.3); replying NON 4.04 could ping-pong with a client that
            // RSTs unexpected NONs. A CON is rejected with an empty RST echoing
            // the MID — this is also the CoAP ping (Code=0, Type=CON) reply.
            if (!IsRequest(request))
            {
                if (request.Type == CoapCode.TypeCon)
                {
                    var rst = new CoapMessage
                    {
                        Type = CoapCode.TypeRst,
                        Code = CoapCode.Empty,
                        MessageId = request.MessageId,
                        Token = Array.Empty<byte>(),
                        Payload = Array.Empty<byte>(),
                    };
                    SendSafe(udp, rst, remote);
                }
                if (request.Code == CoapCode.Empty && request.Type == CoapCode.TypeCon)
                    LogRequest("Ping", "/(ping)", null, CoapCode.Empty, null, (int)sw.ElapsedMilliseconds);
                else
                    MozaLog.DebugIfChanged("sdk:coap-non-request", string.Format(
                        CultureInfo.InvariantCulture,
                        "[Sdk] CoAP non-request ignored{0}: type={1} code={2}",
                        request.Type == CoapCode.TypeCon ? " (RST sent)" : string.Empty,
                        request.Type, CoapCode.Format(request.Code)));
                return;
            }

            string uriPath = "/" + request.UriPath;
            string verb = MapVerb(request.Code);

            // Resolve and dispatch.
            CoapResourceResponse resourceResponse;
            CoapResourceHandler? handler = _registry.Resolve(uriPath, out string? deviceId);
            if (handler == null)
            {
                resourceResponse = CoapResourceResponse.NotFound("no handler bound");
            }
            else
            {
                var resourceReq = new CoapResourceRequest(deviceId, request.Payload);

                try
                {
                    switch (request.Code)
                    {
                        case CoapCode.Get:
                            resourceResponse = handler.HandleGet(resourceReq);
                            break;
                        case CoapCode.Post:
                            resourceResponse = handler.HandlePost(resourceReq);
                            break;
                        default:
                            resourceResponse = CoapResourceResponse.MethodNotAllowed(
                                $"verb 0x{request.Code:X2} not implemented");
                            break;
                    }
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[Sdk] handler {handler.GetType().Name} threw: {ex.GetType().Name}: {ex.Message}");
                    resourceResponse = CoapResourceResponse.InternalError(ex.GetType().Name);
                }
            }

            // Observe (RFC 7641). Register/Deregister is best-effort plumbing —
            // Phase 1 has no observe-supporting handlers, so the request still
            // produces a normal 2.05 below. Observe option only echoed when the
            // handler actually advertises support.
            bool emitObserveOption = false;
            uint observeSeq = 0;
            if (handler != null && handler.SupportsObserve && request.TryGetObserve(out uint obsValue))
            {
                if (obsValue == 0)
                {
                    try { _observers.Register(remote, request.Token, uriPath); }
                    catch (Exception ex) { MozaLog.Debug($"[Sdk] Observe register failed: {ex.Message}"); }
                    emitObserveOption = true;
                    observeSeq = 0; // initial response per RFC 7641 §3.4.
                }
                else if (obsValue == 1)
                {
                    try { _observers.Deregister(remote, request.Token); }
                    catch (Exception ex) { MozaLog.Debug($"[Sdk] Observe deregister failed: {ex.Message}"); }
                }
            }

            // Build response message.
            var response = new CoapMessage
            {
                Type = request.Type == CoapCode.TypeCon ? CoapCode.TypeAck : CoapCode.TypeNon,
                Code = resourceResponse.ResponseCode,
                MessageId = request.MessageId,
                Token = request.Token ?? Array.Empty<byte>(),
                Payload = resourceResponse.Payload ?? Array.Empty<byte>(),
            };
            if (resourceResponse.ContentFormat >= 0)
            {
                response.Options.Add(new CoapOption(
                    CoapOptionNumber.ContentFormat,
                    CoapOption.EncodeUInt((uint)resourceResponse.ContentFormat)));
            }
            if (emitObserveOption)
            {
                response.Options.Add(new CoapOption(
                    CoapOptionNumber.Observe,
                    CoapOption.EncodeUInt(observeSeq)));
            }

            SendSafe(udp, response, remote);

            int durationMs = (int)sw.ElapsedMilliseconds;
            LogRequest(verb, uriPath, request.Payload, resourceResponse.ResponseCode, resourceResponse.Reason, durationMs);
        }

        private void TrySendInternalErrorFallback(UdpClient udp, IPEndPoint remote, byte[] datagram)
        {
            try
            {
                if (datagram == null || datagram.Length < 4) return;
                CoapMessage req;
                try { req = CoapMessage.Decode(datagram); }
                catch { return; }
                if (!IsRequest(req)) return;

                var resp = new CoapMessage
                {
                    Type = req.Type == CoapCode.TypeCon ? CoapCode.TypeAck : CoapCode.TypeNon,
                    Code = CoapCode.InternalServerError,
                    MessageId = req.MessageId,
                    Token = req.Token ?? Array.Empty<byte>(),
                    Payload = Array.Empty<byte>(),
                };
                SendSafe(udp, resp, remote);
            }
            catch { /* swallow — last-ditch error path */ }
        }

        /// <summary>A CON or NON message carrying a request-class code (0.01-0.31).</summary>
        private static bool IsRequest(CoapMessage m) =>
            m.Code != CoapCode.Empty
            && CoapCode.Class(m.Code) == 0
            && (m.Type == CoapCode.TypeCon || m.Type == CoapCode.TypeNon);

        private static void SendSafe(UdpClient udp, CoapMessage msg, IPEndPoint remote)
        {
            byte[] encoded;
            try { encoded = msg.Encode(); }
            catch (Exception ex)
            {
                MozaLog.Warn($"[Sdk] CoAP encode failed: {ex.GetType().Name}: {ex.Message}");
                return;
            }
            try { udp.Send(encoded, encoded.Length, remote); }
            catch (ObjectDisposedException) { /* socket closed during shutdown */ }
            catch (SocketException sx) { MozaLog.Debug($"[Sdk] CoAP send: {sx.SocketErrorCode}: {sx.Message}"); }
            catch (Exception ex) { MozaLog.Warn($"[Sdk] CoAP send failed: {ex.GetType().Name}: {ex.Message}"); }
        }

        private static string MapVerb(byte code)
        {
            switch (code)
            {
                case CoapCode.Get: return "GET";
                case CoapCode.Post: return "POST";
                case CoapCode.Put: return "PUT";
                case CoapCode.Delete: return "DELETE";
                case CoapCode.Empty: return "Ping";
                default: return $"0x{code:X2}";
            }
        }

        private void LogRequest(string verb, string uriPath, byte[]? payload, byte responseCode, string? reason, int durationMs)
        {
            string trailing = TrailingSegment(uriPath);

            // Liveness probe (SdkState): first occurrence + a sparse heartbeat only.
            if (LivenessUriTrailingSegments.Contains(trailing))
            {
                int n = BumpCounter(trailing);
                if (n != 1 && (n % LivenessSampleEvery) != 0) return;
                MozaLog.Debug(string.Format(
                    CultureInfo.InvariantCulture,
                    "[Sdk] {0} {1} -> {2} ({3}ms) ({4})",
                    verb, uriPath, CoapCode.Format(responseCode), durationMs,
                    n == 1 ? "first" : $"liveness 1/{LivenessSampleEvery}"));
                return;
            }

            // High-rate motor telemetry writes (Feedforward etc.): sample 1/N.
            if (NoisyUriTrailingSegments.Contains(trailing))
            {
                int n = BumpCounter(trailing);
                if ((n % NoisySampleEvery) != 1) return;
                MozaLog.Debug(string.Format(
                    CultureInfo.InvariantCulture,
                    "[Sdk] {0} {1}{2} -> {3} ({4}ms) (sample 1/{5})",
                    verb, uriPath, DescribePayload(payload), CoapCode.Format(responseCode),
                    durationMs, NoisySampleEvery));
                return;
            }

            // Everything else. POST writes/actions carry their value and surface
            // at Info; rejected/failed requests (4.xx/5.xx) at Warn so a bad
            // CoAP-driven command stands out; reads (GET) and pings go to Debug,
            // repeat-suppressed per verb+URI so a polling client can't evict the
            // ring. The suppression state excludes the duration.
            string payloadText = DescribePayload(payload);
            string reasonText = string.IsNullOrEmpty(reason) ? string.Empty : $" [{reason}]";
            string line = string.Format(
                CultureInfo.InvariantCulture,
                "[Sdk] {0} {1}{2} -> {3} ({4}ms){5}",
                verb, uriPath, payloadText, CoapCode.Format(responseCode), durationMs, reasonText);

            if (CoapCode.Class(responseCode) >= 4)
                MozaLog.Warn(line);
            else if (string.Equals(verb, "POST", StringComparison.Ordinal))
                MozaLog.Info(line);
            else
                MozaLog.DebugIfChanged(
                    "sdk:" + verb + " " + uriPath,
                    payloadText + " " + CoapCode.Format(responseCode) + reasonText,
                    line);
        }

        /// <summary>Increment and return the per-key request counter (liveness/noisy sampling).</summary>
        private int BumpCounter(string key)
        {
            lock (_noisyCounters)
            {
                _noisyCounters.TryGetValue(key, out int n);
                n++;
                _noisyCounters[key] = n;
                return n;
            }
        }

        /// <summary>Last path segment, e.g. ".../&lt;id&gt;/FfbReverse" → "FfbReverse".</summary>
        private static string TrailingSegment(string uriPath)
        {
            if (string.IsNullOrEmpty(uriPath)) return string.Empty;
            int slash = uriPath.LastIndexOf('/');
            return (slash >= 0 && slash < uriPath.Length - 1) ? uriPath.Substring(slash + 1) : uriPath;
        }

        /// <summary>
        /// Render a request body for the log: decoded 4-byte LE int32 when it
        /// matches the motor/wheel scalar shape (e.g. " =1", " =540"), otherwise
        /// short capped hex. Empty string when there is no body (e.g. GET).
        /// </summary>
        private static string DescribePayload(byte[]? payload)
        {
            if (payload == null || payload.Length == 0) return string.Empty;
            if (PayloadCodec.TryDecodeScalarFromLittleEndian(payload, out int value))
                return " =" + value.ToString(CultureInfo.InvariantCulture);

            int cap = Math.Min(payload.Length, 16);
            var sb = new StringBuilder(cap * 3 + 8);
            sb.Append(" [");
            for (int i = 0; i < cap; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(payload[i].ToString("X2"));
            }
            if (payload.Length > cap) sb.Append(" …");
            sb.Append(']');
            return sb.ToString();
        }
    }
}
