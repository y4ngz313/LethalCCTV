using System;
using System.Collections.Generic;
using System.IO;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Which clip family answers a keystroke.</summary>
    internal enum MainframeTypingSource
    {
        None,
        Bundled,
        Vanilla
    }

    /// <summary>
    /// Unity-free rules behind the mainframe audio (#1741): what is allowed to make a sound, how
    /// often, and which clip folder wins. MainframeAudio and MainframeTerminalPages call these so the
    /// regression suite can run the same rules without a game.
    /// </summary>
    internal static class MainframeAudioPolicy
    {
        internal const string ClipSubfolder = "Mainframe";

        internal const float TypingVolume = 0.30f;
        internal const double TypingMinIntervalSeconds = 0.045;
        internal const int TypingVoiceCount = 2;

        internal const float IdleBeepMinSeconds = 20f;
        internal const float IdleBeepMaxSeconds = 40f;

        /// <summary>A keystroke is audible only in the local operator's session and only when it
        /// changed the prompt: letters, digits, space and Backspace edit it; arrows, Enter, Escape,
        /// Tab, modifiers and a paste that inserts nothing leave it as it was.</summary>
        internal static bool ShouldStrikeTyping(bool localSession, string previousPrompt, string newPrompt)
        {
            return localSession && !string.Equals(previousPrompt, newPrompt, StringComparison.Ordinal);
        }

        /// <summary>The screen sweep plays when the page kind changes (or on the first page of a
        /// session), not when the same page re-renders under a bumped version.</summary>
        internal static bool ShouldPlayTransition(MainframeTerminalPage? lastSoundedPage, MainframeTerminalPage page)
        {
            return !lastSoundedPage.HasValue || lastSoundedPage.Value != page;
        }

        internal static float NextIdleBeepDelay(float unit01)
        {
            float t = unit01 < 0f ? 0f : (unit01 > 1f ? 1f : unit01);
            return IdleBeepMinSeconds + t * (IdleBeepMaxSeconds - IdleBeepMinSeconds);
        }

        /// <summary>The shipped Type_0x clips win; the vanilla terminal key clip is only the fallback
        /// for a build whose own clips did not load.</summary>
        internal static MainframeTypingSource PickTypingSource(int bundledClipsLoaded, bool vanillaAvailable)
        {
            if (bundledClipsLoaded > 0)
                return MainframeTypingSource.Bundled;
            return vanillaAvailable ? MainframeTypingSource.Vanilla : MainframeTypingSource.None;
        }

        /// <summary>Folders probed for a mainframe clip, in order. LethalCCTV's own folder is first so a
        /// stale same-named set in another package cannot shadow the clips (or their replacements)
        /// that ship here.</summary>
        internal static IReadOnlyList<string> MainframeClipSearchRoots(
            string cctvAssemblyDir, string companyAssemblyDir, string pluginPath, string appBase)
        {
            var roots = new List<string>(7);
            AddRoot(roots, cctvAssemblyDir);
            AddRoot(roots, companyAssemblyDir);
            AddRoot(roots, pluginPath, "Contracted");
            AddRoot(roots, pluginPath, "y4ngz-Y4NGZCompany");
            AddRoot(roots, pluginPath, "y4ngz-Y4NGZUpgrades");
            AddRoot(roots, pluginPath);
            AddRoot(roots, appBase);
            return roots;
        }

        private static void AddRoot(List<string> roots, string dir, string package = null)
        {
            if (string.IsNullOrEmpty(dir))
                return;

            string root = package == null
                ? Path.Combine(dir, "ContractAudio", ClipSubfolder)
                : Path.Combine(dir, package, "ContractAudio", ClipSubfolder);
            if (!roots.Contains(root))
                roots.Add(root);
        }
    }

    /// <summary>
    /// Caps keyboard clicks: no strike within <see cref="MainframeAudioPolicy.TypingMinIntervalSeconds"/>
    /// of the last accepted one, and at most <see cref="MainframeAudioPolicy.TypingVoiceCount"/>
    /// voices, the next strike taking over the voice that started longest ago.
    /// </summary>
    internal sealed class MainframeTypingVoiceGate
    {
        private readonly double[] _startedAt = new double[MainframeAudioPolicy.TypingVoiceCount];
        private double _lastAccepted = double.NegativeInfinity;

        internal MainframeTypingVoiceGate()
        {
            for (int i = 0; i < _startedAt.Length; i++)
                _startedAt[i] = double.NegativeInfinity;
        }

        internal bool TryStrike(double now, out int voice)
        {
            voice = -1;
            if (now - _lastAccepted < MainframeAudioPolicy.TypingMinIntervalSeconds)
                return false;

            voice = 0;
            for (int i = 1; i < _startedAt.Length; i++)
            {
                if (_startedAt[i] < _startedAt[voice])
                    voice = i;
            }

            _startedAt[voice] = now;
            _lastAccepted = now;
            return true;
        }
    }
}
