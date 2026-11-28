using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal readonly struct CctvStoreListing
    {
        internal readonly bool ListedInStore;
        internal readonly bool AlwaysInStock;
        internal readonly int Price;
        internal readonly string LogLine;

        internal CctvStoreListing(bool listedInStore, bool alwaysInStock, int price, string logLine)
        {
            ListedInStore = listedInStore;
            AlwaysInStock = alwaysInStock;
            Price = price;
            LogLine = logLine;
        }
    }

    /// <summary>CCTV has one vanilla seller, regardless of which terminal presentation is loaded.</summary>
    internal static class CCTVTerminalUnlockableListing
    {
        internal const int DefaultPrice = 200;

        /// <summary>The store price: the configured value clamped at zero, or the default when unset.</summary>
        internal static int ResolvePrice(int? configuredPrice)
        {
            return configuredPrice.HasValue ? Math.Max(0, configuredPrice.Value) : DefaultPrice;
        }

        internal static CctvStoreListing Resolve(int? configuredPrice, bool shipSystemsLoaded)
        {
            int price = ResolvePrice(configuredPrice);
            string presentation = shipSystemsLoaded
                ? "Ship Systems is installed; its custom terminal, when enabled, lists it on SHIP UPGRADES."
                : "Ship Systems is not installed; the vanilla store lists it.";
            return new CctvStoreListing(true, true, price,
                $"[LethalCCTV] Registered CCTV Terminal as a vanilla store ship upgrade for {price} credits; {presentation}");
        }
    }
}
