using UnityEngine;
using Y4NGZCore.Modules;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>Client-local stock-card presentation. Never changes profile state or intro timing.</summary>
    internal static class CctvPlanetCardPresentation
    {
        private static readonly CctvPlanetCardSession Session = new CctvPlanetCardSession();
        private static readonly int Intro = Animator.StringToHash("PlanetIntro");
        private static readonly int IntroReplay = Animator.StringToHash("PlanetIntro 0");
        private static HUDManager _hud;
        private static int _openedFrame;

        internal static void Register() => ModuleCapabilityRegistry.Register(
            ModuleCapabilities.FacilitySecurity, CctvFacilitySecurityStatus.Instance);

        internal static void Begin()
        {
            End();
            HUDManager hud = HUDManager.Instance;
            if (hud == null || hud.planetIntroAnimator == null || !hud.planetIntroAnimator.isActiveAndEnabled)
                return;
            _hud = hud;
            _openedFrame = Time.frameCount;
            Session.Begin(hud.planetInfoSummaryText, CctvFacilitySecurityStatus.Instance);
        }

        internal static void Tick()
        {
            if (ReferenceEquals(_hud, null) || Time.frameCount == _openedFrame)
                return;
            Animator animator = _hud != null ? _hud.planetIntroAnimator : null;
            if (animator != null && animator.isActiveAndEnabled)
            {
                AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);
                if ((state.shortNameHash == Intro || state.shortNameHash == IntroReplay) && state.normalizedTime < 1f)
                    return;
                if (animator.IsInTransition(0))
                {
                    AnimatorStateInfo next = animator.GetNextAnimatorStateInfo(0);
                    if ((next.shortNameHash == Intro || next.shortNameHash == IntroReplay) && next.normalizedTime < 1f)
                        return;
                }
            }
            End();
        }

        internal static void End()
        {
            Session.End();
            _hud = null;
        }
    }
}
