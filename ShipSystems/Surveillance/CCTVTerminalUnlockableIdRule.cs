using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Pure BCL identification and stamping rules for <see cref="CCTVTerminalUnlockable"/>'s
    /// prefab template and live network clones. Linked directly into CctvGameplayRegression.
    /// </summary>
    internal static class CCTVTerminalUnlockableIdRule
    {
        // The prefab name feeds the NetworkObject GlobalObjectIdHash, so it stays stable.
        internal const string PrefabName = "Y4NGZ_CCTVTerminal_Furniture";
        internal const string PrefabCloneName = PrefabName + "(Clone)";
        internal const string PlaceableHandleName = "CCTVTerminal_PlaceableHandle";

        /// <summary>
        /// True when <paramref name="objectName"/> names the CCTV Terminal furniture root or its
        /// Unity/NGO instantiated clone (<c>Y4NGZ_CCTVTerminal_Furniture</c> or
        /// <c>Y4NGZ_CCTVTerminal_Furniture(Clone)</c>). Rejects other ship furniture such as Fuel Chute.
        /// </summary>
        internal static bool IsFurnitureRootName(string objectName)
        {
            if (string.IsNullOrEmpty(objectName))
                return false;

            return string.Equals(objectName, PrefabName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(objectName, PrefabCloneName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when <paramref name="handleName"/> names the CCTV Terminal's placeable handle child.
        /// </summary>
        internal static bool IsPlaceableHandleName(string handleName)
        {
            return !string.IsNullOrEmpty(handleName)
                && string.Equals(handleName, PlaceableHandleName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when a candidate scene/NGO object is a live CCTV Terminal furniture clone (never the
        /// hidden prefab template) that must be stamped with the resolved <c>unlockablesList</c> index.
        /// </summary>
        internal static bool IsLiveFurnitureInstance(
            bool isTemplateRoot,
            uint expectedPrefabHash,
            uint candidatePrefabHash,
            string candidateRootName,
            string candidateHandleName)
        {
            if (isTemplateRoot)
                return false;

            if (expectedPrefabHash != 0u && candidatePrefabHash == expectedPrefabHash)
                return true;

            return IsFurnitureRootName(candidateRootName) || IsPlaceableHandleName(candidateHandleName);
        }

        /// <summary>
        /// True when <paramref name="resolvedListIndex"/> is a valid <c>unlockablesList</c> index and
        /// <paramref name="currentUnlockableId"/> does not yet match it (for example DawnLib's stale
        /// purchase-counter ID 40 vs the real list index 43).
        /// </summary>
        internal static bool NeedsStamp(int currentUnlockableId, int resolvedListIndex)
        {
            return resolvedListIndex >= 0 && currentUnlockableId != resolvedListIndex;
        }
    }
}
