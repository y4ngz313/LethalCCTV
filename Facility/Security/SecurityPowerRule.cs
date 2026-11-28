namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// #1741: whether the facility power comes back after a security shutdown, by vanilla's own
    /// rules. Unity-free so the regression harness runs it as shipped; the vanilla state is read by
    /// <see cref="SecurityShutdownService"/>.
    /// </summary>
    internal static class SecurityPowerRule
    {
        /// <summary>
        /// Vanilla keeps the facility power off: the apparatus is out (RoundManager.SwitchPower
        /// sends no power-on once <c>powerOffPermanently</c> is set, RoundManager.cs:2693-2698) or
        /// a breaker lever is down (BreakerBox.SwitchBreaker powers on only at
        /// <c>leversSwitchedOff &lt;= 0</c> and powers off above it, BreakerBox.cs:66-77).
        /// </summary>
        internal static bool HeldOffByVanilla(bool powerOffPermanently, bool hasBreaker, int leversSwitchedOff)
        {
            return powerOffPermanently || (hasBreaker && leversSwitchedOff > 0);
        }

        /// <summary>
        /// Host, when the shutdown ends: whether it switches the power back on. It does when the
        /// shutdown is what keeps the power off: it cut the power while it was on, or the hold
        /// refused a power-on vanilla would have run (a breaker lever that landed mid-hold, before or
        /// after the cut). Never against the breaker or the apparatus.
        /// </summary>
        /// <param name="powerCut">The shutdown's own power cut ran.</param>
        /// <param name="powerOnAtBegin">The power was on when the shutdown began.</param>
        /// <param name="refusedPowerOn">The hold refused a power-on vanilla would have run.</param>
        internal static bool RestoresAtEnd(bool powerCut, bool powerOnAtBegin, bool refusedPowerOn,
            bool powerOffPermanently, bool hasBreaker, int leversSwitchedOff)
        {
            return !HeldOffByVanilla(powerOffPermanently, hasBreaker, leversSwitchedOff) &&
                   ((powerCut && powerOnAtBegin) || refusedPowerOn);
        }

        /// <summary>
        /// Every peer, when a siren pulse ends: whether its restore leaves the facility lights dark
        /// rather than relighting them. They stay dark while vanilla holds the power off, or while
        /// the power is off and no shutdown restore is on its way.
        /// </summary>
        internal static bool LightsStayOff(bool powerOffPermanently, bool hasBreaker, int leversSwitchedOff,
            bool facilityPowerOn, bool restorePending)
        {
            return HeldOffByVanilla(powerOffPermanently, hasBreaker, leversSwitchedOff) ||
                   (!facilityPowerOn && !restorePending);
        }
    }
}
