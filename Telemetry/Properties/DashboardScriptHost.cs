using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Azom.UI.DjsonImport;
using SimHub.Plugins.OutputPlugins.Dash.GLCDTemplating;
using SimHub.Plugins.OutputPlugins.Dash.TemplatingCommon;

namespace Azom.Telemetry
{
    /// <summary>
    /// Runs the formulas of a converted dashboard: SimHub's engine with the script folder that
    /// <see cref="DashboardCarrier"/> wrote. One engine for all channels of a dashboard, as in
    /// SimHub's own dashboards.
    ///
    /// <para>A round of a large dashboard takes longer than a telemetry tick, so reading a channel
    /// gives its last value and has the next one worked out in the background: the fast channels
    /// first, the others at most every <see cref="SlowMs"/>.</para>
    /// </summary>
    internal sealed class DashboardScriptHost
    {
        private sealed class Slot
        {
            public string Expression = "";
            public ExpressionValue? Formula;
            public DateTime Wait;
            public DashboardScriptHost Host = null!;
            public bool Fast;
            public int Done;
            public object? Value;
            public int Asked;
        }

        /// <summary>More than the formulas on one channel.</summary>
        private const int MaxAttempts = 32;
        private const int SlowMs = 150;

        private static readonly ConcurrentDictionary<string, DashboardScriptHost> s_hosts
            = new ConcurrentDictionary<string, DashboardScriptHost>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, Slot?> s_slots = new ConcurrentDictionary<string, Slot?>(StringComparer.Ordinal);
        private static readonly Regex s_mapping = new Regex("^" + Regex.Escape(DashboardCarrier.ScriptPrefix) + @"([0-9a-f]+)\*/", RegexOptions.CultureInvariant);

        private readonly ConcurrentQueue<Slot> _fast = new ConcurrentQueue<Slot>();
        private readonly ConcurrentQueue<Slot> _slow = new ConcurrentQueue<Slot>();
        private readonly string _folder;
        private NCalcEngineBase? _engine;
        private bool _failed;
        private bool _warned;
        private int _working;

        /// <summary>Where the script folders are.</summary>
        internal static string Root => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AzomPlugin.LocalDataFolder, "DashboardScripts");

        private DashboardScriptHost(string folder) => _folder = folder;

        internal static bool Handles(string expression) => expression.StartsWith(DashboardCarrier.ScriptPrefix, StringComparison.Ordinal);

        /// <summary>Whether a mapping that <see cref="Handles"/> accepts changes all the time.</summary>
        internal static bool IsFast(string expression) => expression.EndsWith(DashboardCarrier.FastMark + ")", StringComparison.Ordinal);

        /// <summary>The last value of a mapping that <see cref="Handles"/> accepts; null before the first.</summary>
        internal static object? Read(string expression)
        {
            var slot = s_slots.GetOrAdd(expression, Open);
            if (slot == null) return null;
            slot.Host.Ask(slot);
            return Volatile.Read(ref slot.Value);
        }

        private static Slot? Open(string expression)
        {
            var m = s_mapping.Match(expression);
            if (!m.Success) return null;
            return new Slot
            {
                Expression = expression,
                Formula = (ExpressionValue)expression,
                Host = s_hosts.GetOrAdd(m.Groups[1].Value, hash => new DashboardScriptHost(Path.Combine(Root, hash))),
                Fast = IsFast(expression),
                Done = unchecked(Environment.TickCount - SlowMs),
            };
        }

        internal static double ReadDouble(string expression)
        {
            switch (Read(expression))
            {
                case null: return 0.0;
                case bool b: return b ? 1.0 : 0.0;
                case string s: return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ? n : 0.0;
                case IConvertible c: return c.ToDouble(CultureInfo.InvariantCulture);
                default: return 0.0;
            }
        }

        internal static string? ReadString(string expression) => Convert.ToString(Read(expression), CultureInfo.InvariantCulture);

        private void Ask(Slot slot)
        {
            if (!slot.Fast && unchecked(Environment.TickCount - Volatile.Read(ref slot.Done)) < SlowMs) return;
            if (_failed || Interlocked.Exchange(ref slot.Asked, 1) != 0) return;
            (slot.Fast ? _fast : _slow).Enqueue(slot);
            if (Interlocked.CompareExchange(ref _working, 1, 0) == 0) ThreadPool.QueueUserWorkItem(_ => Work());
        }

        private void Work()
        {
            do
            {
                while (_fast.TryDequeue(out var slot) || _slow.TryDequeue(out slot))
                {
                    Volatile.Write(ref slot.Asked, 0);
                    try
                    {
                        if (Engine() is NCalcEngineBase engine && DateTime.UtcNow >= slot.Wait) Volatile.Write(ref slot.Value, Evaluate(engine, slot));
                    }
                    catch (Exception ex)
                    {
                        if (!_warned) MozaLog.Warn($"[AZOM] converted dashboard: a formula failed (first only): {ex.GetType().Name}: {ex.Message}");
                        _warned = true;
                    }
                    Volatile.Write(ref slot.Done, Environment.TickCount);
                }
                Volatile.Write(ref _working, 0);
            }
            while ((!_fast.IsEmpty || !_slow.IsEmpty) && Interlocked.CompareExchange(ref _working, 1, 0) == 0);
        }

        // A channel carries many formulas. When one of them makes SimHub give up on the channel,
        // DjsonCarry.js leaves that one out the next time, so asking again gets the others.
        private static object? Evaluate(NCalcEngineBase engine, Slot slot)
        {
            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                if (engine.ParseValue(slot.Formula!) is object value) return value;
                engine.AllowLogging = false; // SimHub's log has the first.
                slot.Formula = (ExpressionValue)slot.Expression;
            }
            slot.Wait = DateTime.UtcNow.AddSeconds(30);
            return null;
        }

        // Only the one worker gets here.
        private NCalcEngineBase? Engine()
        {
            if (_engine != null || _failed) return _engine;
            _failed = true;
            if (!Directory.Exists(_folder))
            {
                MozaLog.Warn($"[AZOM] converted dashboard: its script folder is gone, convert it again: {_folder}");
                return null;
            }
            var engine = new NCalcEngineBase { UseStrictJSIsolation = () => false, UseCache = false };
            engine.SetExtraJavasccriptExtensionsDirectory(_folder);
            _failed = false;
            return _engine = engine;
        }
    }
}
