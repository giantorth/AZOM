using System;
using Azom.Mcp;
using System.Linq;
using Azom.Devices.StalksTruckSim;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    /// <summary>A key as the settings store it, shown by name where it has one.</summary>
    internal sealed class KeyValue : CatalogValue
    {
        public override string Type => "key";

        public override JToken Show(JToken raw) => KeyCodes.NameOf((string?)raw);

        public override JToken Read(JToken given)
        {
            string? s = given is JValue { Type: JTokenType.String } v ? (string?)v : null;
            ushort code = KeyCodes.Parse(s);
            if (code == 0)
                throw new McpToolException($"needs the name of a key, like \"K\", \"F5\", \"Minus\", \"Numpad0\", \"Up\" or \"LeftShift\", not {Text(given)}");
            return KeyCodes.Encode(code);
        }

        public override void Describe(JObject into) => into["format"] = "a key by its name on a US keyboard, like \"K\", \"F5\", \"Minus\", \"[\", \"Numpad0\", \"Up\"";
    }

    /// <summary>What a stalk position does, as a short text. Raw is [kind, key, stage].</summary>
    internal sealed class StalkActionValue : CatalogValue
    {
        private static readonly KeyValue s_key = new KeyValue();

        private static readonly (StalkActionKind Kind, string Text)[] s_kinds =
        {
            (StalkActionKind.None, "none"),
            (StalkActionKind.Momentary, "tap"),
            (StalkActionKind.HeldKey, "hold"),
            (StalkActionKind.LatchKey, "latch"),
            (StalkActionKind.ReleaseHeld, "release latched"),
            (StalkActionKind.IndicatorLeft, "indicator left"),
            (StalkActionKind.IndicatorRight, "indicator right"),
            (StalkActionKind.IndicatorCancel, "indicator cancel"),
            (StalkActionKind.WiperStage, "wiper stage"),
            (StalkActionKind.WiperSingleSwipe, "wiper swipe"),
            (StalkActionKind.LightStage, "light stage"),
        };

        private static bool TakesKey(StalkActionKind k) => k is StalkActionKind.Momentary or StalkActionKind.HeldKey or StalkActionKind.LatchKey;
        private static bool TakesStage(StalkActionKind k) => k is StalkActionKind.WiperStage or StalkActionKind.LightStage;

        internal static JArray Raw(StalkAction? a) => new JArray((int)(a?.Kind ?? StalkActionKind.None), a?.Key ?? "", a?.Stage ?? 0);

        /// <summary>Null for a position that does nothing.</summary>
        internal static StalkAction? Action(JToken raw) => (StalkActionKind)(int)raw[0]! == StalkActionKind.None ? null
            : new StalkAction { Kind = (StalkActionKind)(int)raw[0]!, Key = (string?)raw[1] ?? "", Stage = (int)raw[2]! };

        public override string Type => "stalk action";

        public override JToken Show(JToken raw)
        {
            var kind = (StalkActionKind)(int)raw[0]!;
            string text = s_kinds.FirstOrDefault(k => k.Kind == kind).Text ?? $"unknown ({(int)kind})";
            if (TakesStage(kind)) return $"{text} {(int)raw[2]!}";
            if (!TakesKey(kind)) return text;
            string key = (string)s_key.Show(raw[1]!)!;
            return key.Length > 0 ? $"{text} {key}" : $"{text} (no key chosen)";
        }

        public override JToken Read(JToken given)
        {
            string s = given is JValue { Type: JTokenType.String } v ? ((string)v!).Trim() : "";
            foreach (var (kind, text) in s_kinds)
            {
                bool more = TakesKey(kind) || TakesStage(kind);
                if (!more && s.Equals(text, StringComparison.OrdinalIgnoreCase)) return Raw(new StalkAction { Kind = kind });
                if (!more || !s.StartsWith(text + " ", StringComparison.OrdinalIgnoreCase)) continue;
                string rest = s.Substring(text.Length + 1).Trim();
                if (TakesKey(kind)) return Raw(new StalkAction { Kind = kind, Key = (string)s_key.Read(rest)! });
                if (rest.Length == 1 && rest[0] >= '0' && rest[0] <= '9') return Raw(new StalkAction { Kind = kind, Stage = rest[0] - '0' });
            }
            throw new McpToolException($"needs {Forms}, not {Text(given)}");
        }

        private static readonly string Forms = "one of " + string.Join(", ", s_kinds.Select(k =>
            $"\"{k.Text}{(TakesKey(k.Kind) ? " <key>" : TakesStage(k.Kind) ? " <number from 0>" : "")}\""));

        public override void Describe(JObject into) => into["format"] = Forms;
    }
}
