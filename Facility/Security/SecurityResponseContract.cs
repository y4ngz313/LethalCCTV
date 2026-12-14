using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>Security response kinds selected by the host only. Meltdown stands in place of
    /// Shutdown on its rung: it starts a FacilityMeltdown meltdown, or acts as Shutdown when none
    /// can start.</summary>
    public enum SecurityResponseKind { Drone, Mark, Siren, Shutdown, Meltdown, Warning, Investigate, Alert, Burst }

    /// <summary>The source of a security trip.</summary>
    public enum SecurityTripOrigin { Camera, Mainframe }

    /// <summary>Security trip details supplied to responders on the host only.</summary>
    public readonly struct SecurityTripContext
    {
        /// <summary>Spotted player: <c>PlayerControllerB.playerClientId</c>, the index into <c>StartOfRound.allPlayerScripts</c>. For a mainframe trip, the player who failed the game.</summary>
        public readonly ulong PlayerClientId;
        /// <summary>Trip point: the spotted player's position, or the mainframe for a mainframe trip.</summary>
        public readonly Vector3 Position;
        public readonly SecurityTripOrigin Origin;
        /// <summary>Heat tier after this trip, 1-4.</summary>
        public readonly int HeatTier;
        /// <summary>Highest tier this landing allows, independent of stash count.</summary>
        public readonly int CapTier;

        internal readonly bool Investigation;

        public SecurityTripContext(ulong playerClientId, Vector3 position, SecurityTripOrigin origin, int heatTier, int capTier)
            : this(playerClientId, position, origin, heatTier, capTier, false) { }

        internal SecurityTripContext(ulong playerClientId, Vector3 position, SecurityTripOrigin origin, int heatTier, int capTier, bool investigation)
        {
            Investigation = investigation;
            PlayerClientId = playerClientId;
            Position = position;
            Origin = origin;
            HeatTier = heatTier;
            CapTier = capTier;
        }
    }

    /// <summary>Security response callbacks invoked on the host only.</summary>
    public interface ISecurityResponder
    {
        /// <summary>Dispatches a response to a trip on the host only. True when the response is on
        /// its way to the trip (for the drone: launched, redirected or queued).</summary>
        bool Dispatch(in SecurityTripContext ctx);

        /// <summary>Recalls all responses for security off or round end on the host only.</summary>
        void RecallAll();

        /// <summary>Holds or releases response despawning on the host only.</summary>
        void SetHoldDespawn(bool hold);
    }

    /// <summary>Responder registration for dispatch on the host only.</summary>
    public static class SecurityResponders
    {
        private static readonly Dictionary<SecurityResponseKind, ISecurityResponder> Responders =
            new Dictionary<SecurityResponseKind, ISecurityResponder>(4);

        /// <summary>Registers a responder on the host only, replacing the previous instance.</summary>
        public static void Register(SecurityResponseKind kind, ISecurityResponder responder)
        {
            if (responder != null)
                Responders[kind] = responder;
        }

        /// <summary>Unregisters the matching responder instance on the host only.</summary>
        public static void Unregister(SecurityResponseKind kind, ISecurityResponder responder)
        {
            if (Responders.TryGetValue(kind, out ISecurityResponder current) && ReferenceEquals(current, responder))
                Responders.Remove(kind);
        }

        /// <summary>Finds a registered responder for use on the host only.</summary>
        public static bool TryGet(SecurityResponseKind kind, out ISecurityResponder responder)
        {
            return Responders.TryGetValue(kind, out responder);
        }
    }
}
