using System;
using System.Threading;
using Azom.Hardware;

namespace Azom.Sdk.Resources
{
    /// <summary>
    /// An SDK property backed by one <see cref="MozaData"/> int: GET = its ASCII text,
    /// POST = a 4-byte LE int32 written through the device's write gate. A null reader
    /// or command marks that side a gap: 4.04 (GET) / 4.05 (POST) and one
    /// <see cref="MozaLog.Warn"/> per resource per session. Build one with
    /// <see cref="Scalars"/>.
    /// </summary>
    internal sealed class ScalarResource : CoapResourceHandler
    {
        private readonly string _family;
        private readonly string _name;
        private readonly MozaData _data;
        private readonly Func<MozaData, int>? _read;
        private readonly string? _command;
        private readonly Action<string, int> _write;
        // Added to the MozaData value on GET, and to the posted value on POST: where
        // MozaData keeps a shifted form of the wire value (raw 1..3 stored as 0..2).
        private readonly int _getOffset;
        private readonly int _postOffset;
        private int _gapWarned;

        internal ScalarResource(string family, string name, MozaData data, Func<MozaData, int>? read,
            string? command, Action<string, int> write, int getOffset = 0, int postOffset = 0)
        {
            _family = family;
            _name = name ?? throw new ArgumentNullException(nameof(name));
            _data = data ?? throw new ArgumentNullException(nameof(data));
            _read = read;
            _command = command;
            _write = write;
            _getOffset = getOffset;
            _postOffset = postOffset;
        }

        public override CoapResourceResponse HandleGet(CoapResourceRequest req)
        {
            if (_read == null)
            {
                WarnGapOnce("GET source MozaData field");
                return CoapResourceResponse.NotFound($"{_name}: no MozaData source");
            }
            return CoapResourceResponse.Content(
                PayloadCodec.EncodeScalarAsAsciiText(_read(_data) + _getOffset),
                PayloadCodec.CFOctetStream);
        }

        public override CoapResourceResponse HandlePost(CoapResourceRequest req)
        {
            if (_command == null)
            {
                WarnGapOnce("POST target command");
                return CoapResourceResponse.MethodNotAllowed($"{_name}: no hardware command");
            }
            if (!PayloadCodec.TryDecodeScalarFromLittleEndian(req.Payload, out int value))
                return CoapResourceResponse.BadRequest("expected 4-byte LE int32");
            _write(_command, value + _postOffset);
            return CoapResourceResponse.Valid();
        }

        // Each resource is constructed once at bind time, so the instance flag is the
        // per-session one; Interlocked keeps it to one line however hard the URI is hit.
        private void WarnGapOnce(string what)
        {
            if (Interlocked.CompareExchange(ref _gapWarned, 1, 0) == 0)
                MozaLog.Warn($"[AZOM.Sdk] {_family} gap: {_name} missing {what}");
        }
    }

    /// <summary>The <see cref="ScalarResource"/> of each device family: its write gate.</summary>
    internal static class Scalars
    {
        /// <summary>Base-connected gate; an SDK write overrides the profile value.</summary>
        public static ScalarResource Motor(MozaData data, HardwareApplier hw, string name,
            Func<MozaData, int>? read, string? command, bool asFloat = false)
            => new ScalarResource("Motor", name, data, read, command,
                asFloat ? (c, v) => hw.WriteFloatIfBaseConnected(c, v) : (Action<string, int>)((c, v) => hw.WriteOverrideIfBaseConnected(c, v)));

        public static ScalarResource Wheel(MozaData data, HardwareApplier hw, string name,
            Func<MozaData, int>? read, string? command, int getOffset = 0, int postOffset = 0)
            => new ScalarResource("Wheel", name, data, read, command,
                (c, v) => hw.WriteIfWheelDetected(c, v), getOffset, postOffset);

        /// <summary>The pedals are their own CDC device: writes gate on PedalsDetected.</summary>
        public static ScalarResource Pedal(MozaData data, HardwareApplier hw, string name,
            Func<MozaData, int>? read, string? command, bool asFloat = false)
            => new ScalarResource("Pedal", name, data, read, command,
                asFloat ? (c, v) => hw.WriteFloatIfPedalsDetected(c, v, profileBacked: false) : (Action<string, int>)((c, v) => hw.WriteIfPedalsDetected(c, v, profileBacked: false)));

        public static ScalarResource Handbrake(MozaData data, HardwareApplier hw, string name,
            Func<MozaData, int>? read, string? command, bool asFloat = false)
            => new ScalarResource("Handbrake", name, data, read, command,
                asFloat ? (c, v) => hw.WriteFloatIfHandbrakeDetected(c, v, profileBacked: false) : (Action<string, int>)((c, v) => hw.WriteIfHandbrakeDetected(c, v, profileBacked: false)));

        /// <summary>The standalone display sub-device: writes gate on dash detection.</summary>
        public static ScalarResource Display(MozaData data, HardwareApplier hw, string name,
            Func<MozaData, int>? read, string? command)
            => new ScalarResource("Display", name, data, read, command, (c, v) => hw.WriteIfDashDetected(c, v));
    }
}
