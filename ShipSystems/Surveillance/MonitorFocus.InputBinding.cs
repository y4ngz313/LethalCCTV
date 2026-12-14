using System;
using System.Runtime.CompilerServices;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class MonitorFocus
    {
        /// <summary>
        /// True when <see cref="LethalCCTVInputActions"/> could not be constructed, which
        /// in practice means an InputUtils older than the one we compile against won the version
        /// resolution (0.6.3 has no <c>BindingPathEnums.KeyboardControl</c>, so the type fails to
        /// load). Everything else in MonitorFocus still initialises; only the keyboard
        /// bindings are gone.
        /// </summary>
        internal static bool InputBindingsUnavailable { get; private set; }

        /// <summary>
        /// Builds and wires the focus-mode key bindings, returning false when the installed
        /// InputUtils cannot support them.
        ///
        /// The two-method split is deliberate and load-bearing. A missing type is raised when the
        /// method that *references* it is JIT-compiled, not when the failing line executes, so a
        /// try/catch inside a method that names <see cref="LethalCCTVInputActions"/> would never
        /// run — the throw happens on entry to that same method. This wrapper mentions no
        /// InputUtils-dependent type, so its catch is in place before
        /// <see cref="BindInputActionsCore"/> is compiled at the call below.
        /// </summary>
        private static bool TryBindInputActions()
        {
            CCTVStationEvents.ChairEntered -= OnRadarSyncChairEntered;
            CCTVStationEvents.ChairExited -= OnRadarSyncChairExited;
            CCTVStationEvents.ChairEntered += OnRadarSyncChairEntered;
            CCTVStationEvents.ChairExited += OnRadarSyncChairExited;
            InputSystem.onActionChange -= OnFocusBindingsChanged;
            InputSystem.onActionChange += OnFocusBindingsChanged;
            try
            {
                BindInputActionsCore();
                InputBindingsUnavailable = false;
                return true;
            }
            catch (Exception ex)
            {
                InputBindingsUnavailable = true;
                _inputActions = null;

                string versionNote = DependencyVersionAudit.DescribeOutdated(DependencyVersionAudit.InputUtilsGuid)
                                     ?? "the installed LethalCompanyInputUtils does not provide the key bindings this build was compiled against";

                SurveillanceBootstrap.Log?.LogError(
                    $"[LethalCCTV] CCTV monitor keyboard controls are disabled: {versionNote}. " +
                    $"{DependencyVersionAudit.UpdateAdvice} The monitor itself still works, but exiting focus, " +
                    $"pane cycling, paging, the radar view, zoom, device commands, marker pings and the walkie key will not respond. " +
                    $"Underlying error: {ex}");
                return false;
            }
        }

        /// <summary>
        /// Drops the focus-mode key bindings. Split from <see cref="Shutdown"/> for the same
        /// reason <see cref="TryBindInputActions"/> is split from Initialize: a shutdown must not
        /// throw a TypeLoadException just because the profile carries an old InputUtils.
        /// </summary>
        private static void UnbindInputActions()
        {
            CCTVStationEvents.ChairEntered -= OnRadarSyncChairEntered;
            CCTVStationEvents.ChairExited -= OnRadarSyncChairExited;
            InputSystem.onActionChange -= OnFocusBindingsChanged;
            OnRadarSyncChairExited(null);
            if (_inputActions == null)
                return;

            try
            {
                UnbindInputActionsCore();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] Failed to unbind CCTV monitor keyboard controls: {ex.Message}");
            }

            _inputActions = null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnbindInputActionsCore()
        {
            _inputActions.ExitFocusKeyE.performed -= OnExitFocusPerformed;
            _inputActions.ExitFocusKeyEscape.performed -= OnExitFocusPerformed;
            _inputActions.CycleActivePrev.performed -= OnCycleActivePrevPerformed;
            _inputActions.CycleActiveNext.performed -= OnCycleActiveNextPerformed;
            _inputActions.PagePrev.performed -= OnPagePrevPerformed;
            _inputActions.PageNext.performed -= OnPageNextPerformed;
            _inputActions.PageUpKey.performed -= OnPageUpKeyPerformed;
            _inputActions.PageDownKey.performed -= OnPageDownKeyPerformed;
            _inputActions.PingMarker.performed -= OnPingMarkerPerformed;
            _inputActions.WalkiePushToTalk.performed -= OnWalkiePushToTalkPerformed;
            _inputActions.WalkiePushToTalk.canceled -= OnWalkiePushToTalkCanceled;
            _inputActions.RadarZoomPreset.performed -= OnRadarZoomPresetPerformed;
        }

        /// <summary>The focus-mode actions read outside the binding lifecycle, named without the InputUtils type.</summary>
        internal enum FocusAction
        {
            ExitFocus,
            ExitFocusAlternate,
            NavigateLeft,
            NavigateRight,
            NavigateUp,
            NavigateDown,
            PageUp,
            PageDown,
            Ping,
            WalkiePushToTalk,
            RadarHold,
            ZoomIn,
            ZoomOut,
            RadarZoomPreset,
        }

        /// <summary>
        /// One focus-mode action as a plain <see cref="InputAction"/>; null before Initialize, after Shutdown, or
        /// when the installed InputUtils cannot load the bindings. Every read of a CCTV action outside the binding
        /// lifecycle comes through here.
        /// </summary>
        internal static InputAction GetFocusAction(FocusAction action)
        {
            return InputBindingsUnavailable ? null : GetFocusActionCore(action);
        }

        // The one InputUtils-typed read outside the binding lifecycle, isolated for the same JIT reason.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static InputAction GetFocusActionCore(FocusAction action)
        {
            LethalCCTVInputActions actions = _inputActions;
            if (actions == null)
                return null;
            switch (action)
            {
                case FocusAction.ExitFocus: return actions.ExitFocusKeyE;
                case FocusAction.ExitFocusAlternate: return actions.ExitFocusKeyEscape;
                case FocusAction.NavigateLeft: return actions.CycleActivePrev;
                case FocusAction.NavigateRight: return actions.CycleActiveNext;
                case FocusAction.NavigateUp: return actions.PagePrev;
                case FocusAction.NavigateDown: return actions.PageNext;
                case FocusAction.PageUp: return actions.PageUpKey;
                case FocusAction.PageDown: return actions.PageDownKey;
                case FocusAction.Ping: return actions.PingMarker;
                case FocusAction.WalkiePushToTalk: return actions.WalkiePushToTalk;
                case FocusAction.RadarHold: return actions.RadarHold;
                case FocusAction.ZoomIn: return actions.ZoomIn;
                case FocusAction.ZoomOut: return actions.ZoomOut;
                case FocusAction.RadarZoomPreset: return actions.RadarZoomPreset;
                default: return null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BindInputActionsCore()
        {
            _inputActions = new LethalCCTVInputActions();
            _inputActions.ExitFocusKeyE.performed += OnExitFocusPerformed;
            _inputActions.ExitFocusKeyEscape.performed += OnExitFocusPerformed;
            // ←/→ cycle the active pane, ↑/↓ page.
            _inputActions.CycleActivePrev.performed += OnCycleActivePrevPerformed;
            _inputActions.CycleActiveNext.performed += OnCycleActiveNextPerformed;
            _inputActions.PagePrev.performed += OnPagePrevPerformed;
            _inputActions.PageNext.performed += OnPageNextPerformed;
            _inputActions.PageUpKey.performed += OnPageUpKeyPerformed;
            _inputActions.PageDownKey.performed += OnPageDownKeyPerformed;
            _inputActions.PingMarker.performed += OnPingMarkerPerformed;
            _inputActions.WalkiePushToTalk.performed += OnWalkiePushToTalkPerformed;
            _inputActions.WalkiePushToTalk.canceled += OnWalkiePushToTalkCanceled;
            _inputActions.RadarZoomPreset.performed += OnRadarZoomPresetPerformed;
        }
    }
}
