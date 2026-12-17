using System;
using System.Collections.Generic;
using System.Globalization;

namespace Azom.UI.DashboardShare
{
    internal enum FormulaVerdict
    {
        Allowed,
        Empty,
        TooLong,
        Javascript,
        /// <summary>A control, format (zero-width, bidi), surrogate or unassigned
        /// character, or a quote style NCalc doesn't lex.</summary>
        Character,
        /// <summary>Calls a function that isn't on the allowlist.</summary>
        Function,
    }

    internal readonly struct FormulaCheck
    {
        public FormulaCheck(FormulaVerdict verdict, string detail = "")
        {
            Verdict = verdict;
            Detail = detail;
        }

        public FormulaVerdict Verdict { get; }
        /// <summary>The offending function name for <see cref="FormulaVerdict.Function"/>.</summary>
        public string Detail { get; }
        public bool Ok => Verdict == FormulaVerdict.Allowed;
    }

    /// <summary>
    /// What a channel mapping in a shared dashboard may contain: a property path, or NCalc
    /// that only calls allowlisted functions.
    ///
    /// <para>SimHub's formula engine gives every formula <c>readtextfile</c>,
    /// <c>downloadstring</c>, <c>triggeraction</c> and <c>writehid</c>;
    /// <c>NCalcEngineBase.AllowFileAndNetworkFunctions</c> defaults on. A mapping from a
    /// stranger could read a local file and send it to a URL. NCalc resolves functions by
    /// literal name (<c>Ex_ResolveFunction</c>, lower-cased), so checking each called name
    /// is sound. <c>js:</c> is refused outright: JavaScript can build a name at run time.</para>
    ///
    /// <para>Fail-closed: a function SimHub adds later, or one a plugin registers, is
    /// rejected until it is reviewed and added here.</para>
    /// </summary>
    internal static class ShareFormulaPolicy
    {
        internal const int MaxLength = 1024;

        // Lower-case. Pure reads and computations only — no file, network, device or
        // action side effects. Source: SimHub.Plugins NCalcEngineBase.Ex_ResolveFunction
        // and NCalcEngineMethodsRegistry (SimHub 9.x), plus NCalc's built-ins.
        // Left out on purpose: readtextfile, downloadstring, downloadstringasync,
        // triggeraction, writehid, gethidmessage, gethidmessagebyte, dashboarddirectory.
        private static readonly HashSet<string> s_allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            // NCalc
            "abs", "acos", "asin", "atan", "ceiling", "cos", "exp", "floor", "ieeeremainder",
            "log", "log10", "max", "min", "pow", "round", "sign", "sin", "sqrt", "tan",
            "truncate", "if", "in", "not", "and", "or",
            // NCalcEngineBase
            "bestsectortime", "blink", "changed", "compareversions", "currentlapgetsectortime",
            "format", "getrpmtickvalue", "getvalue", "inertia", "isdecreasing", "isincreasing",
            "isnull", "isplayer", "lastlapgetsectortime", "lcase", "left", "maximum", "minimum",
            "padleft", "progress", "prop", "rand", "replace", "right", "scroll",
            "secondstotimespan", "sessionbestlapgetsectortime", "setvalue", "tcase",
            "timesincelastevent", "timespantoseconds", "toshorttime", "ucase",
            // NCalcEngineMethodsRegistry
            "activescreenname", "convertcelsiustouserpreferredunit", "convertkmhtouserpreferredunit",
            "createthreecolorsgradient", "createtwocolorsgradient", "dashactioncount",
            "dashboardheight", "dashboardwidth", "dashrenderareaheight", "dashrenderareawidth",
            "dashrenderhost", "getbestlapopponentleaderboardposition",
            "getbestlapopponentleaderboardposition_playerclassonly",
            "getbestsplitleaderboardposition", "getbestsplitleaderboardposition_playerclassonly",
            "getbestsplittime", "getbestsplittime_playerclassonly", "getcontrolleraxis",
            "getcontrollerbuttonstate", "getcontrollername", "getcontrollerpid",
            "getdeviceaccessorycolor", "getdevicebuttoncolor", "getdevicehardwareledcolor",
            "getdeviceinstanceid", "getdevicetelemetryledcolor", "getdevicetypeid",
            "getdevicetypename", "getleaderboardcarclasscolor", "getleaderboardcarclasscount",
            "getleaderboardcarclassname", "getleaderboardcarclassopponentscount",
            "getleaderboardcarclasstextcolor", "getopponentleaderboardposition",
            "getopponentleaderboardposition_aheadbehind",
            "getopponentleaderboardposition_aheadbehind_playerclassonly",
            "getopponentleaderboardposition_playerclassonly", "getplayerleaderboardposition",
            "getsimucubeanaloginputstate", "getsimucubebuttonstate", "getsimucubemultiswitchstate",
            "isbuttonpressed", "loopingtimer", "mapthreecolors", "maptwocolors", "repeatindex",
            "rootdashboardscreenname", "widgetactioncount",
        };

        internal static FormulaCheck Check(string? formula)
        {
            if (string.IsNullOrWhiteSpace(formula)) return new FormulaCheck(FormulaVerdict.Empty);
            string s = formula!;
            if (s.Length > MaxLength) return new FormulaCheck(FormulaVerdict.TooLong);

            foreach (char c in s)
            {
                if (c == '\r' || c == '\n' || c == '\t') continue;
                switch (char.GetUnicodeCategory(c))
                {
                    case UnicodeCategory.Control:
                    case UnicodeCategory.Format:
                    case UnicodeCategory.Surrogate:
                    case UnicodeCategory.PrivateUse:
                    case UnicodeCategory.OtherNotAssigned:
                    case UnicodeCategory.LineSeparator:
                    case UnicodeCategory.ParagraphSeparator:
                        return new FormulaCheck(FormulaVerdict.Character);
                }
            }

            // ExpressionValue's own test (Trim, ToLowerInvariant, culture-sensitive
            // StartsWith — which ignores zero-width characters), plus the ordinal form.
            string t = s.Trim();
            if (t.ToLowerInvariant().StartsWith("js:")
                || t.StartsWith("js:", StringComparison.OrdinalIgnoreCase))
                return new FormulaCheck(FormulaVerdict.Javascript);

            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\'')
                {
                    // NCalc string: backslash escapes, single quotes only.
                    i++;
                    while (i < s.Length)
                    {
                        if (s[i] == '\\') { i += 2; continue; }
                        if (s[i] == '\'') { i++; break; }
                        i++;
                    }
                }
                else if (c == '[')
                {
                    // Parameter: everything up to ']' is a name, never code. Braces get no
                    // such treatment — if a lexer skipped them, their content would run.
                    int close = s.IndexOf(']', i + 1);
                    i = close < 0 ? s.Length : close + 1;
                }
                else if (c == '"' || c == '`')
                {
                    return new FormulaCheck(FormulaVerdict.Character);
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                    int k = i;
                    while (k < s.Length && char.IsWhiteSpace(s[k])) k++;
                    if (k < s.Length && s[k] == '(')
                    {
                        string name = s.Substring(start, i - start);
                        if (!IsAllowedFunction(name)) return new FormulaCheck(FormulaVerdict.Function, name);
                    }
                }
                else if (char.IsDigit(c))
                {
                    // A number ends at the first letter, so "2readtextfile(" still lexes
                    // the name as a call.
                    while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
                }
                else
                {
                    i++;
                }
            }
            return new FormulaCheck(FormulaVerdict.Allowed);
        }

        private static bool IsAllowedFunction(string name)
        {
            foreach (char ch in name)
                if (ch > 0x7F) return false;   // ToLower() is culture-sensitive in SimHub
            string lower = name.ToLowerInvariant();
            if (s_allowed.Contains(lower)) return true;
            // driver<field>(pos) / driversector<field>(…) resolve only through SimHub's
            // opponent-data providers: reads.
            return lower.StartsWith("driver", StringComparison.Ordinal) && lower.Length > "driver".Length;
        }
    }
}
