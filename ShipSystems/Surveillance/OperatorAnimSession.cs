using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// One operator's animation state over an Interactions API session:
    /// animator parameter driving, joystick smoothing, and the procedural
    /// arm pose that keeps the hands on the station controls.
    /// Used for the local operator (event-fed) and for remote operators
    /// (network-fed) alike.
    /// </summary>
    internal sealed partial class OperatorAnimSession
    {
        private const float ButtonPressLayerSeconds = 1.0f;
        private const string FirstPersonLeftHandPath =
            "ScavengerModelArmsOnly/metarig/spine.003/shoulder.L/arm.L_upper/arm.L_lower/hand.L";
        private const string FirstPersonRightHandPath =
            "ScavengerModelArmsOnly/metarig/spine.003/shoulder.R/arm.R_upper/arm.R_lower/hand.R";
        private const string FirstPersonLeftUpperArmPath =
            "ScavengerModelArmsOnly/metarig/spine.003/shoulder.L/arm.L_upper";
        private const string FirstPersonRightUpperArmPath =
            "ScavengerModelArmsOnly/metarig/spine.003/shoulder.R/arm.R_upper";
        private const float PresentationHiddenScale = 0.0001f;

        private static readonly int JoystickXHash = Animator.StringToHash(Y4NGZPlayerAnimationBridge.JoystickXFloat);
        private static readonly int JoystickYHash = Animator.StringToHash(Y4NGZPlayerAnimationBridge.JoystickYFloat);
        private static readonly int EnterHash = Animator.StringToHash(Y4NGZPlayerAnimationBridge.EnterTrigger);
        private static readonly int OperatorIdleStateHash = Animator.StringToHash("CCTVOperatorFullBody.OperatorIdle");
        private static readonly int RealArmsIdleStateHash = Animator.StringToHash("CCTVFirstPersonArms.RealArmsIdle");
        private static readonly int OperatorIdleShortStateHash = Animator.StringToHash("OperatorIdle");
        private static readonly int RealArmsIdleShortStateHash = Animator.StringToHash("RealArmsIdle");

        private static InteractionBeginPresentationState _interactionBeginPresentation;

        private sealed class InteractionBeginPresentationState
        {
            internal PlayerControllerB Player;
            internal Transform RightShoulder;
            internal Vector3 RightShoulderScale = Vector3.one;
            internal bool RightShoulderCaptured;
            internal bool RightShoulderHidden;
        }

        private sealed class ApiPoseTransformSnapshot
        {
            internal string Label;
            internal Transform Transform;
            internal Vector3 LocalPosition;
            internal Quaternion LocalRotation = Quaternion.identity;
        }

        private readonly bool _isLocal;
        private Animator _animator;
        private bool _interactionsApiMode;
        private bool _stationOverlayMode;
        private bool _radarLookRequested;
        private float _radarLookWeight;
        private float _stationButtonTapUntil;
        private bool _interactionsApiUsesDedicatedViewmodel;
        private object _interactionsApiHandle;
        private float _interactionsApiStartedAt;
        private float _apiSavedAnimatorSpeed = 1f;
        private float _apiEnterEvaluatedClipSeconds;
        private bool _apiEnterSpeedOwned;
        private float _interactionsApiExitStartedAt;
        private bool _interactionsApiFeedFlipFired;
        private readonly Dictionary<int, AnimatorControllerParameterType> _parameterTypes =
            new Dictionary<int, AnimatorControllerParameterType>();

        private bool _active;
        private bool _cameraControlActive;
        private Vector2 _joystickSmoothed;
        private readonly CctvJoystickSteering _joystickSteering;
        // The lever contact point belongs to the rendered palm, not to the
        // wrist target. Resolve the palm center from the live finger-root
        // geometry in hand-local orientation space, then aim the wrist so
        // that anatomical point lands on top of the live grip. The fallback
        // matches the roughly 8 cm wrist-to-palm span of the FP rig.
        internal const float ApiLeverGripPalmOffsetMeters = 0.023f;
        private const float ApiLeverPalmKnuckleFraction = 0.58f;
        private static readonly Vector3 ApiLeverFallbackLocalPalmOffset =
            new Vector3(0f, 0.08f, 0f);
        private static readonly string[] ApiLeverPalmKnuckleBoneNames =
            { "finger2.L", "finger3.L", "finger4.L", "finger5.L" };
        private bool _apiLeverContactLogged;
        private bool _apiLeverPalmOffsetResolved;
        private Vector3 _apiLeverPalmLocalOffset;
        private string _apiLeverPalmOffsetSource;
        private bool _apiLeverContactSamplePending;
        private bool _apiLeverContactPostSolveLogged;
        private Vector3 _apiLeverContactSampleLiveGrip;
        private Vector3 _apiLeverContactSampleDesiredPalm;
        private Vector3 _apiLeverContactSampleWristTarget;
        private Vector3 _apiLeverContactSampleLocalPalmOffset;
        private bool _windingDown;
        private int _operatorFullBodyLayer = -1;
        private int _firstPersonArmsLayer = -1;
        private int _buttonPressLayer = -1;
        private int _glanceLayer = -1;
        private float _buttonPressLayerUntil;
        private int _buttonPressActionId;
        private Transform _firstPersonRightHandTarget;
        private Transform _firstPersonLeftHandTarget;
        private bool _firstPersonRightHandTargetMissingLogged;
        private bool _firstPersonLeftHandTargetMissingLogged;
        private ManualArmIkChain _manualLeftArmIk;
        private ManualArmIkChain _manualRightArmIk;
        private bool _apiManualArmIkChainsUnavailableLogged;
        private bool _apiManualArmIkFirstSolvedLogged;
        private float _apiManualArmIkNextCaptureAttemptAt;
        private Transform _firstPersonArmsRoot;
        private Vector3 _savedFirstPersonArmsRootLocalPosition;
        private Quaternion _savedFirstPersonArmsRootLocalRotation = Quaternion.identity;
        private Renderer _firstPersonArmsRenderer;
        private Transform _rightArmPresentationShoulder;
        private Vector3 _rightArmPresentationCachedLocalScale = Vector3.one;
        private bool _rightArmPresentationScaleCaptured;
        private bool _rightArmPresentationHidden;
        private ApiPoseTransformSnapshot[] _apiPoseChainSnapshots =
            Array.Empty<ApiPoseTransformSnapshot>();
        private GameObject _leftShoulderCapPlug;
        private GameObject _rightShoulderCapPlug;
        private Renderer _leftShoulderCapPlugRenderer;
        private Renderer _rightShoulderCapPlugRenderer;
        private SkinnedMeshRenderer _cachedApiShoulderCapArmsRenderer;
        private Transform _cachedApiShoulderCapArmsRoot;
        private bool _shoulderCapPlugUnavailableLogged;

        private sealed class ManualArmIkChain
        {
            internal string Side;
            internal Transform Root;
            internal Transform Mid;
            internal Transform Tip;
            internal Transform Target;
            internal float UpperLength;
            internal float LowerLength;
            internal Quaternion TargetToTipRotation = Quaternion.identity;
            internal int LastSolvedFrame = -1;
            internal float LastTipTargetDistance = -1f;
            internal Vector3 LastRootPosition;
            internal float LastRootTargetDistance = -1f;
            internal float LastReach = -1f;
            internal string LastPoleHint = "<not-solved>";
            internal bool HasStablePole;
            internal Transform StablePoleReference;
            internal Vector3 StablePoleReferenceDirection;
        }

        internal PlayerControllerB Player { get; private set; }
        internal bool IsActive => _active;
        internal bool IsWindingDown => _windingDown;
        internal bool IsLocal => _isLocal;
        internal bool UsesInteractionsApi => _interactionsApiMode;
        internal bool UsesDedicatedLocalViewmodel =>
            _interactionsApiMode && _interactionsApiUsesDedicatedViewmodel;
        internal bool CameraControlActive => _cameraControlActive;
        internal Vector2 JoystickCommand => _joystickSteering.Requested;

        internal OperatorAnimSession(PlayerControllerB player, bool isLocal)
        {
            Player = player;
            _isLocal = isLocal;
            _joystickSteering = new CctvJoystickSteering(isLocal, CCTVOperatorStation.JoystickIdleAfterSeconds);
        }
    }
}
