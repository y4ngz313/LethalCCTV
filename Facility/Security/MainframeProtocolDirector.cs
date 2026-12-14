using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Lockdown;
namespace Y4NGZCompany.Facility.Security
{
    internal static class MainframeProtocolDirector
    {
        private static MainframeProtocolEvent _activeEvent;
        private static float _activeUntil;
        // True while the CCTV security alarm is holding the lockdown gates.
        // Engaged on the alarm's rising edge, released on its falling edge —
        // the alarm timer itself (refreshed by detection) is the duration.
        private static bool _alarmLockdownEngaged;
        // Containment Breach wave-start pulse: a fixed-length alarm *presentation*
        // window (facility blackout, fixture strobe + siren, camera lens strobe)
        // with none of the security semantics — no detection, no lockdown, no
        // alarm-timer refresh. Driven from MoonContractState.SpawnContainmentWave,
        // which runs deterministically on every machine (same local path as the
        // wave voice lines), so the window needs no networking of its own.
        private static float _wavePulseVisualUntil;

        internal static bool IsProtocolAlarmVisualActive =>
            (_activeEvent != MainframeProtocolEvent.None && Time.unscaledTime < _activeUntil)
            || Time.unscaledTime < _wavePulseVisualUntil;

        internal static void ResetRound()
        {
            _activeEvent = MainframeProtocolEvent.None;
            _activeUntil = 0f;
            _alarmLockdownEngaged = false;
            _wavePulseVisualUntil = 0f;
            LockdownGates.End();
            // The lock's tile flicker and bar red end before the pulse restores, so
            // neither restore meets the other's lights.
            CctvTripTileReaction.ResetRound();
            CctvSecurityLightPulse.ResetRound();
        }

        // Time-boxed alarm pulse for a Containment Breach wave start: the normal
        // alarm look for exactly `seconds` (blackout via CctvSecurityLightPulse,
        // fixture/lens strobe via IsProtocolAlarmVisualActive), ended by the
        // pulse's existing smooth restore.
        internal static void BeginContainmentWavePulse(float seconds)
        {
            float duration = Mathf.Max(0f, seconds);
            if (duration <= 0f) return;
            _wavePulseVisualUntil = Time.unscaledTime + duration;
            CctvSecurityLightPulse.StartPulse(duration);
        }

        internal static void Tick()
        {
            CctvSecurityLightPulse.Tick();
            CctvSecurityConfig config = CctvSecurityConfig.Current;
            if (!config.Enabled)
                return;

            UpdateAlarmLockdown();
        }

        // Security containment: while the CCTV alarm runs, the lockdown gates
        // stay closed for the alarm's full (detection-refreshed) duration.
        // The alarm state is network-replicated, so every machine takes the
        // same edges. The gates are shared with the drill and the Containment
        // Breach contract; never release while another holder is live.
        private static void UpdateAlarmLockdown()
        {
            bool alarmGatesEnabled = SurveillanceBootstrap.Config?.AlarmLockdownGates?.Value ?? true;
            bool alarmActive = alarmGatesEnabled && CctvSecurityDirector.IsDisruptiveAlarmActive;
            if (alarmActive)
            {
                bool firstEdge = !_alarmLockdownEngaged;
                _alarmLockdownEngaged = true;
                // Also covers a mid-alarm re-close: if another holder (contract
                // completion) opened the shared gates while the alarm still
                // runs, the doors come back down.
                if (!LockdownGates.Active)
                {
                    LockdownGates.Prepare();
                    LockdownGates.Begin();
                    LockdownGates.PlaySlam();
                    CctvModuleConfig.Log?.LogInfo(
                        $"[MoonContracts.CctvSecurity] ALARM_LOCKDOWN {(firstEdge ? "engaged" : "re-engaged")} (security alarm).");
                }
            }
            else if (_alarmLockdownEngaged)
            {
                _alarmLockdownEngaged = false;
                if (_activeEvent != MainframeProtocolEvent.LockdownDrill && CanReleaseSharedGates())
                {
                    LockdownGates.End();
                    CctvModuleConfig.Log?.LogInfo("[MoonContracts.CctvSecurity] ALARM_LOCKDOWN released (alarm ended).");
                }
            }
        }

        internal static void CancelForSecurityDisable()
        {
            bool holdingGates = _activeEvent == MainframeProtocolEvent.LockdownDrill || _alarmLockdownEngaged;
            _alarmLockdownEngaged = false;
            _wavePulseVisualUntil = 0f;
            if (holdingGates && CanReleaseSharedGates())
                LockdownGates.End();

            _activeEvent = MainframeProtocolEvent.None;
            _activeUntil = 0f;
            CctvSecurityLightPulse.Restore();
        }

        internal static bool BeginManualEvent(MainframeProtocolEvent evt)
        {
            switch (evt)
            {
                case MainframeProtocolEvent.LockdownDrill:
                    BeginEvent(MainframeProtocolEvent.LockdownDrill, 10f);
                    return true;
                default:
                    return false;
            }
        }

        internal static bool EndManualEvent(MainframeProtocolEvent evt)
        {
            if (evt == MainframeProtocolEvent.LockdownDrill && CanReleaseSharedGates())
                LockdownGates.End();

            if (_activeEvent == evt || evt == MainframeProtocolEvent.None)
            {
                _activeEvent = MainframeProtocolEvent.None;
                _activeUntil = 0f;
                CctvSecurityLightPulse.Restore();
                return true;
            }

            return false;
        }
        private static void BeginEvent(MainframeProtocolEvent evt, float duration)
        {
            _activeEvent = evt;
            _activeUntil = Time.unscaledTime + duration;
            CctvSecurityLightPulse.StartPulse(duration);
            Announce(evt);

            switch (evt)
            {
                case MainframeProtocolEvent.LockdownDrill:
                    LockdownGates.Prepare();
                    LockdownGates.Begin();
                    LockdownGates.PlaySlam();
                    break;
            }
        }

        // The lockdown gates are shared: the drill, the CCTV alarm, and the
        // Containment Breach contract can all be holding them. A holder that
        // finishes may only open the doors when no other holder is live.
        private static bool CanReleaseSharedGates()
        {
            return !_alarmLockdownEngaged
                && !ContractsBridge.ContainmentLockdownHeld;
        }

        private static void Announce(MainframeProtocolEvent evt)
        {
            string text = evt switch
            {
                MainframeProtocolEvent.LockdownDrill => "LOCKDOWN DRILL",
                _ => "MAINFRAME PROTOCOL"
            };

            HUDManager.Instance?.DisplayTip("FACILITY ANNOUNCER", text, false, false, "LC_Tip1");
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts.CctvSecurity] ANNOUNCER {text}");
        }
    }
}

