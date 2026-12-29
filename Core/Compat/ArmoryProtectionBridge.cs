using System;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using GameNetcodeStuff;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// Worn gear from Better Armory that hides its wearer from machines, asked by reflection so
    /// LethalCCTV loads and runs without it. Without Better Armory, or with one that has no
    /// version 1 of <c>BetterArmory.PlayerProtectionApi</c>, the answer is always no. Resolved on
    /// the first question, which comes from a running round, after every plugin has loaded.
    /// </summary>
    internal static class ArmoryProtectionBridge
    {
        private const string PluginGuid = "com.y4ngz.betterarmory";
        private const string ApiType = "BetterArmory.PlayerProtectionApi";
        private const int ApiVersion = 1;

        private static Func<PlayerControllerB, bool> _hide;
        private static bool _resolved, _failed;

        /// <summary>
        /// Call when a machine has this player in range and in sight, as often as it looks. True:
        /// it must not see them, and the piece's battery drains while such calls come. Sight only:
        /// touch and sound still reach them. An answer that throws is a no for that look, logged once.
        /// </summary>
        internal static bool TryHideFromMachine(PlayerControllerB player)
        {
            if (!_resolved)
                Resolve();
            if (_hide == null || player == null)
                return false;

            try
            {
                return _hide(player);
            }
            catch (Exception error)
            {
                if (!_failed)
                {
                    _failed = true;
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV] Better Armory's hiding gear failed to answer: " + error.GetBaseException().Message);
                }

                return false;
            }
        }

        private static void Resolve()
        {
            _resolved = true;
            if (!Chainloader.PluginInfos.TryGetValue(PluginGuid, out PluginInfo armory) || armory.Instance is null)
                return;

            try
            {
                Type api = armory.Instance.GetType().Assembly.GetType(ApiType);
                if (!(api?.GetField("Version")?.GetRawConstantValue() is int version) || version != ApiVersion)
                {
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV] Better Armory has no worn protection this build can ask (PlayerProtectionApi version {ApiVersion}).");
                    return;
                }

                _hide = (Func<PlayerControllerB, bool>)Delegate.CreateDelegate(
                    typeof(Func<PlayerControllerB, bool>), api.GetMethod("TryHideFromMachine", new[] { typeof(PlayerControllerB) }));
            }
            catch (Exception error)
            {
                _hide = null;
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV] Better Armory's hiding gear is unavailable: " + error.GetBaseException().Message);
            }
        }
    }
}
