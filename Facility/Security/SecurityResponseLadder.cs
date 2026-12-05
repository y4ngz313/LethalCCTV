using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// The parsed <c>Trip Responses</c> config (#1741): comma-separated rungs for heat tiers 1, 2, ...
    /// where each rung joins response kinds with '+'. A tier past the last rung repeats the last rung.
    /// <c>meltdown</c> stands in place of <c>shutdown</c>: a rung that names it drops its shutdown and
    /// runs the meltdown after its other kinds. UnityEngine-free so the regression harness runs the
    /// production parser.
    /// </summary>
    public sealed class SecurityResponseLadder
    {
        private static readonly SecurityResponseKind[] NoKinds = new SecurityResponseKind[0];

        private readonly SecurityResponseKind[][] _rungs;
        private readonly string[] _unknownKinds;

        private SecurityResponseLadder(SecurityResponseKind[][] rungs, string[] unknownKinds)
        {
            _rungs = rungs;
            _unknownKinds = unknownKinds;
        }

        public int Count => _rungs.Length;

        /// <summary>Kind names that matched no response kind, each once, in order of first appearance.</summary>
        public IReadOnlyList<string> UnknownKinds => _unknownKinds;

        /// <summary>Parses rungs split on ',' and kinds split on '+', trimmed and case-insensitive. An empty
        /// rung has no kinds; blank or null text has no rungs.</summary>
        public static SecurityResponseLadder Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return new SecurityResponseLadder(new SecurityResponseKind[0][], new string[0]);

            string[] rungTexts = text.Split(',');
            var rungs = new SecurityResponseKind[rungTexts.Length][];
            var unknown = new List<string>();
            var kinds = new List<SecurityResponseKind>(4);
            for (int r = 0; r < rungTexts.Length; r++)
            {
                kinds.Clear();
                string[] kindTexts = rungTexts[r].Split('+');
                for (int k = 0; k < kindTexts.Length; k++)
                {
                    string name = kindTexts[k].Trim();
                    if (name.Length == 0)
                        continue;

                    if (TryParseKind(name, out SecurityResponseKind kind))
                    {
                        if (!kinds.Contains(kind))
                            kinds.Add(kind);
                    }
                    else if (!ContainsIgnoreCase(unknown, name))
                    {
                        unknown.Add(name);
                    }
                }

                if (kinds.Remove(SecurityResponseKind.Meltdown))
                {
                    kinds.Remove(SecurityResponseKind.Shutdown);
                    kinds.Add(SecurityResponseKind.Meltdown);
                }

                rungs[r] = kinds.Count == 0 ? NoKinds : kinds.ToArray();
            }

            return new SecurityResponseLadder(rungs, unknown.ToArray());
        }

        /// <summary>The distinct kinds of the rung for 1-based <paramref name="tier"/>, in written order
        /// with a meltdown last. A tier past the last rung uses the last rung; no rungs or a tier below 1
        /// gives no kinds.</summary>
        public IReadOnlyList<SecurityResponseKind> RungKinds(int tier)
        {
            if (_rungs.Length == 0 || tier < 1)
                return NoKinds;

            return _rungs[Math.Min(tier, _rungs.Length) - 1];
        }

        private static bool TryParseKind(string name, out SecurityResponseKind kind)
        {
            if (string.Equals(name, "drone", StringComparison.OrdinalIgnoreCase))
                kind = SecurityResponseKind.Drone;
            else if (string.Equals(name, "mark", StringComparison.OrdinalIgnoreCase))
                kind = SecurityResponseKind.Mark;
            else if (string.Equals(name, "siren", StringComparison.OrdinalIgnoreCase))
                kind = SecurityResponseKind.Siren;
            else if (string.Equals(name, "shutdown", StringComparison.OrdinalIgnoreCase))
                kind = SecurityResponseKind.Shutdown;
            else if (string.Equals(name, "meltdown", StringComparison.OrdinalIgnoreCase))
                kind = SecurityResponseKind.Meltdown;
            else
            {
                kind = default;
                return false;
            }

            return true;
        }

        private static bool ContainsIgnoreCase(List<string> values, string value)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (string.Equals(values[i], value, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
