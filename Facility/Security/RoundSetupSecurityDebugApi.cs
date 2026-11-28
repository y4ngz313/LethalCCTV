using System;
using System.Text;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.RoundSetup;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Host-only debug controls for a round's facility security, called by Y4NGZDebugTools.
    /// A changing call answers "ok: " or "refused: " and one sentence, never throws, and writes
    /// nothing to a save or a config file; clients see the result through the replicated profile.
    ///
    /// These names and signatures are a reflection contract for Y4NGZDebugTools: do not rename or
    /// re-shape them.
    /// </summary>
    public static class RoundSetupSecurityDebugApi
    {
        private const string HostOnly = "refused: host only";
        private const string NotInGame = "refused: not in a game.";
        private const string NotRolled = "refused: This round has no security roll yet; ForceNextLanding sets the next landing.";

        /// <summary>Forces the next landing's security roll; <paramref name="mode"/> is "on" or "off".
        /// A one-shot clears when used and when that landing's ship leaves; a sticky one stays until <see cref="Clear"/>.</summary>
        public static string ForceNextLanding(string mode, bool sticky)
        {
            try
            {
                string refusal = RefuseUnlessHost();
                if (refusal != null)
                    return refusal;

                string trimmed = mode?.Trim();
                bool on = string.Equals(trimmed, "on", StringComparison.OrdinalIgnoreCase);
                if (!on && !string.Equals(trimmed, "off", StringComparison.OrdinalIgnoreCase))
                    return "refused: Mode must be on or off.";

                SecurityTripDirector.ForcedSecurity.Set(on, sticky);
                string state = on ? "on" : "off";
                return sticky
                    ? $"ok: Security is forced {state} for every landing until cleared."
                    : $"ok: Security is forced {state} for the next landing.";
            }
            catch (Exception ex)
            {
                return InternalError(nameof(ForceNextLanding), ex);
            }
        }

        /// <summary>Turns security on or off for the rest of the running round.</summary>
        public static string SetNow(bool active)
        {
            try
            {
                string refusal = RefuseUnlessHost();
                if (refusal != null)
                    return refusal;
                if (!SecurityTripDirector.HasRolledServer)
                    return NotRolled;

                return active ? TurnOn() : TurnOff();
            }
            catch (Exception ex)
            {
                return InternalError(nameof(SetNow), ex);
            }
        }

        /// <summary>Clears the force; the running round keeps what it has.</summary>
        public static string Clear()
        {
            try
            {
                string refusal = RefuseUnlessHost();
                if (refusal != null)
                    return refusal;

                RoundSetupForce<bool> slot = SecurityTripDirector.ForcedSecurity;
                if (!slot.IsSet)
                    return "ok: No security force was set.";

                slot.Clear();
                return "ok: The security force is cleared; the running round keeps its security.";
            }
            catch (Exception ex)
            {
                return InternalError(nameof(Clear), ex);
            }
        }

        /// <summary>One line of JSON. The forced part is the host's store (null on a client); the
        /// profile is the replicated one, so a client reads what the host published.</summary>
        public static string GetStateJson()
        {
            try
            {
                bool host = CctvNetworkRole.IsServer();
                RoundSetupForce<bool> slot = SecurityTripDirector.ForcedSecurity;
                SecurityProfile profile = CctvSecurityState.Current;
                var json = new StringBuilder(320);
                json.Append("{\"authority\":\"").Append(host ? "host" : "client").Append("\",\"forced\":");
                if (host && slot.IsSet)
                {
                    json.Append("{\"mode\":\"").Append(slot.Value ? "on" : "off")
                        .Append("\",\"sticky\":").Append(Flag(slot.Sticky))
                        .Append(",\"landing\":\"").Append(slot.BoundToLanding ? "this" : "next").Append("\"}");
                }
                else
                {
                    json.Append("null");
                }

                json.Append(",\"forcedThisRound\":");
                if (host)
                {
                    bool? round = SecurityTripDirector.ForcedThisRoundServer;
                    json.Append('"').Append(round == null ? "none" : round.Value ? "on" : "off").Append('"');
                }
                else
                {
                    json.Append("null");
                }

                json.Append(",\"profile\":{\"known\":").Append(Flag(profile.Known))
                    .Append(",\"active\":").Append(Flag(profile.Active))
                    .Append(",\"securityOff\":").Append(Flag(profile.SecurityOff))
                    .Append(",\"tier\":\"").Append(profile.TierLetter)
                    .Append("\",\"capTier\":").Append(profile.CapTier)
                    .Append(",\"heat\":").Append((int)profile.Heat)
                    .Append(",\"trips\":").Append(profile.Trips)
                    .Append(",\"shutdown\":").Append(Flag(profile.Shutdown))
                    .Append("},\"detectionAllowed\":").Append(Flag(SecurityTripDirector.DetectionAllowed))
                    .Append('}');
                return json.ToString();
            }
            catch (Exception ex)
            {
                return InternalError(nameof(GetStateJson), ex);
            }
        }

        private static string TurnOff()
        {
            bool wasActive = SecurityTripDirector.ActiveServer;
            bool wasSecurityOff = SecurityTripDirector.SecurityOffServer;
            SecurityTripDirector.ApplyForcedOffServer();
            if (!wasActive)
                return "ok: Security is already off: this round rolled it inactive.";
            if (wasSecurityOff)
                return "ok: Security is already off: Security Off is in effect.";
            return "ok: Security is off for the rest of this round: the siren, drones, shutdown and mark end, "
                + "and turrets, mines and spike traps stay disabled.";
        }

        private static string TurnOn()
        {
            if (MainframeSupport.Active == null)
                return "refused: This round has no mainframe carrier, so no client could see the security profile.";

            bool wasOn = SecurityTripDirector.ActiveServer && !SecurityTripDirector.SecurityOffServer;
            bool wasSecurityOff = SecurityTripDirector.SecurityOffServer;
            SecurityTripDirector.ApplySecurityOnServer();

            var text = new StringBuilder(wasOn
                ? "ok: Security was already on and stays on for the rest of this round"
                : "ok: Security is on for the rest of this round");
            if (CctvSecurityConfig.Current.AllCamerasPassive)
                text.Append("; All Cameras Passive keeps every camera passive");
            else if (!wasOn)
                text.Append("; the next tick picks a new active camera set");
            if (ContractsBridge.IsContainmentBreachContractActive())
                text.Append("; Containment Breach stops camera detection and camera trips while it runs");
            if (wasSecurityOff)
                text.Append("; turrets, mines and spike traps switched off while it was off stay off, a Security Off "
                    + "already used on the mainframe stays used, and recalled drones stay home until a trip sends one");
            return text.Append('.').ToString();
        }

        private static string RefuseUnlessHost()
        {
            if (StartOfRound.Instance == null)
                return NotInGame;
            return CctvNetworkRole.IsServer() ? null : HostOnly;
        }

        private static string InternalError(string method, Exception ex)
        {
            CctvModuleConfig.Log?.LogError($"[MoonContracts.CctvSecurity] RoundSetupSecurityDebugApi.{method} failed: {ex}");
            return $"refused: internal error: {ex.Message.TrimEnd('.')}.";
        }

        private static string Flag(bool value) => value ? "true" : "false";
    }
}
