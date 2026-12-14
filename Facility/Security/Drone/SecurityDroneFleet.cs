using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// #1741: the host's drone manager. It mirrors the live bays, the round's vanilla vents and the drones into
    /// <see cref="SecurityDroneFleetModel"/>, which makes every decision, and carries the model's
    /// actions out: bay sequences, vent opens, spawns through <c>RoundManager.SpawnEnemyGameObject</c>, drone
    /// commands, despawns and the Drone Core drop. Every entry point is a no-op on a client.
    /// Player ids are <c>PlayerControllerB.playerClientId</c> (the allPlayerScripts index).
    /// </summary>
    internal static class SecurityDroneFleet
    {
        private static readonly SecurityDroneFleetModel Model = new SecurityDroneFleetModel();
        private static readonly Dictionary<ulong, SecurityDroneAI> Drones = new Dictionary<ulong, SecurityDroneAI>();
        private static readonly HashSet<ulong> KnownBayIds = new HashSet<ulong>();
        private static readonly HashSet<ulong> SeenBayIds = new HashSet<ulong>();
        private static readonly List<ulong> ScratchIds = new List<ulong>();
        private static readonly List<SecurityDroneAI> ScratchDrones = new List<SecurityDroneAI>();
        // A bay sequence outlives the decision that started it; these tell its action whether the
        // round was reset or a recall came in meanwhile.
        private static int _roundGeneration;
        private static int _recallGeneration;

        // #1741 X2: the vent fallback. Spawn 0.6 m into the room from the vent's floor node, at hover height.
        private const float VentIntoRoomMeters = 0.6f;
        private const float VentNavSampleMeters = 2f;
        private static readonly Func<int, float> VentCost = ComputeVentCost;
        private static readonly Vector3[] VentPathCorners = new Vector3[64];
        private static NavMeshPath _ventPath;
        private static Vector3 _ventCostFrom;

        internal static bool HoldDespawn => Model.HoldDespawn;
        internal static int LiveCount => Model.LiveCount;

        /// <summary>
        /// Host: sends a drone after <paramref name="targetPlayerIndex"/>, last seen at
        /// <paramref name="position"/>. Order: launch from the nearest free bay while a slot is free; else retarget the
        /// live drone already chasing that player; else re-arm the nearest idle (returning or holding) drone; else queue the
        /// request while live, pending and queued drones are under Max Alive (it replays when a bay frees,
        /// <see cref="OnBayFreed"/>); else launch from the vanilla vent with the shortest NavMesh path while a slot is free;
        /// else retarget the nearest live drone. <paramref name="context"/> is appended to the log line. Returns the kind
        /// the fleet decided on, or <see cref="DroneFleetActionKind.None"/> on a client, for a refused dispatch, when there
        /// is no drone to send, or when the drone to retarget is gone. A bay launch counts once its opening sequence starts.
        /// </summary>
        internal static DroneFleetActionKind Dispatch(ulong targetPlayerIndex, Vector3 position, string context = null, bool investigation = false)
        {
            if (!CctvNetworkRole.IsServer())
                return DroneFleetActionKind.None;
            string request = $"Dispatch player={FormatPlayer(targetPlayerIndex)} at {FormatPoint(position)}"
                + (string.IsNullOrEmpty(context) ? string.Empty : " " + context);
            if (!CanDispatch(request))
                return DroneFleetActionKind.None;

            RefreshModel();
            int ventsInRound = RefreshVents();
            int maxAlive = SecurityDroneSettings.MaxAlive;
            int queuedBefore = Model.QueuedCount;
            _ventCostFrom = position;
            DroneFleetAction action = Model.Dispatch(targetPlayerIndex, ToPoint(position), maxAlive, Time.time, request, VentCost, investigation);
            switch (action.Kind)
            {
                case DroneFleetActionKind.Launch:
                    Log($"{request} -> launch from bay {action.BayId} as {SecurityDroneMath.FeedLabel(action.Slot)} (live {Model.LiveCount}/{maxAlive}).");
                    if (!ExecuteLaunch(action, targetPlayerIndex, position, investigation))
                        return DroneFleetActionKind.None;
                    break;
                case DroneFleetActionKind.LaunchFromVent:
                    if (!ExecuteVentLaunch(action, targetPlayerIndex, position, request, maxAlive))
                        return DroneFleetActionKind.None;
                    break;
                case DroneFleetActionKind.Retarget:
                    if (Drones.TryGetValue(action.DroneId, out SecurityDroneAI drone) && drone != null)
                    {
                        Log($"{request} -> retarget drone #{action.DroneId} ({drone.Label}, was {drone.ServerState}).");
                        drone.ServerRetarget(targetPlayerIndex, position);
                    }
                    else
                    {
                        Log($"{request} -> retarget drone #{action.DroneId} failed (drone gone).");
                        Model.RemoveDrone(action.DroneId);
                        return DroneFleetActionKind.None;
                    }
                    break;
                case DroneFleetActionKind.Queued:
                    // A repeat trip for an already queued player only refreshes its entry, so it logs once.
                    if (Model.QueuedCount > queuedBefore)
                        Log($"Dispatch queued for player {FormatPlayer(targetPlayerIndex)} (bay busy)");
                    break;
                default:
                    if (Model.VentCount > 0)
                        Log($"{request} -> none (no free bay, no free slot and no live drone; live {Model.LiveCount}/{maxAlive}).");
                    else
                        Log($"{request} -> none (no free bay, no vent and no live drone; live {Model.LiveCount}/{maxAlive}).{DescribeMissingVents(ventsInRound)}");
                    break;
            }

            return action.Kind;
        }

        /// <summary>
        /// Host, from a bay whose sequence just ended: launches the oldest queued dispatch that has not
        /// expired (<see cref="SecurityDroneFleetModel.QueuedDispatchExpirySeconds"/>). Round reset, recall and disconnect
        /// empty the model's queue, so a request from before them cannot fire.
        /// </summary>
        internal static void OnBayFreed()
        {
            if (!CctvNetworkRole.IsServer() || Model.QueuedCount == 0)
                return;

            try
            {
                if (!SecurityDroneSettings.Enabled || SecurityDroneAssets.DroneEnemyType == null || RoundManager.Instance == null)
                    return;

                RefreshModel();
                int maxAlive = SecurityDroneSettings.MaxAlive;
                DroneFleetAction action = Model.Replay(Time.time, SecurityDroneFleetModel.QueuedDispatchExpirySeconds, maxAlive, out string request);
                if (action.Kind != DroneFleetActionKind.Launch)
                    return;

                Log($"Dispatch replayed for player {FormatPlayer(action.TargetClientId)}");
                Log($"{request} -> launch from bay {action.BayId} as {SecurityDroneMath.FeedLabel(action.Slot)} (live {Model.LiveCount}/{maxAlive}).");
                ExecuteLaunch(action, action.TargetClientId, new Vector3(action.Goal.X, action.Goal.Y, action.Goal.Z));
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Queued dispatch replay failed: {e}");
            }
        }

        // The checks every dispatch passes before the model decides; a replay passes them again.
        private static bool CanDispatch(string request)
        {
            if (!SecurityDroneSettings.Enabled)
            {
                Log(request + " -> ignored (Security Drone disabled).");
                return false;
            }
            if (SecurityDroneAssets.DroneEnemyType == null || RoundManager.Instance == null)
            {
                Log(request + " -> ignored (no drone prefab or no round).");
                return false;
            }
            return true;
        }

        /// <summary>Host: every live drone flies home (security off or round end); pending launches are dropped.</summary>
        internal static void RecallAll()
        {
            if (!CctvNetworkRole.IsServer())
                return;
            _recallGeneration++;
            List<DroneFleetAction> actions = Model.RecallAll();
            int recalled = 0;
            for (int i = 0; i < actions.Count; i++)
            {
                if (!Drones.TryGetValue(actions[i].DroneId, out SecurityDroneAI drone) || drone == null)
                    continue;
                drone.ServerReturnHome();
                recalled++;
            }
            Log($"Recall: {recalled} drone(s) returning home (live {Model.LiveCount}).");
        }

        /// <summary>Host: while held, drones that reach home hover at their bay; releasing docks them.</summary>
        internal static void SetHoldDespawn(bool hold)
        {
            if (!CctvNetworkRole.IsServer())
                return;
            List<DroneFleetAction> actions = Model.SetHoldDespawn(hold);
            int docking = 0;
            for (int i = 0; i < actions.Count; i++)
            {
                DroneFleetAction action = actions[i];
                if (action.Kind != DroneFleetActionKind.Despawn)
                    continue;
                if (!Drones.TryGetValue(action.DroneId, out SecurityDroneAI drone) || drone == null)
                    continue;
                // Drones still flying home or waiting on a busy bay dock on their own.
                if (drone.ServerState != DroneState.Holding)
                    continue;
                if (TryDock(drone))
                    docking++;
                else
                    drone.ServerReturnHome();
            }
            Log($"Hold despawn {(hold ? "on" : "off")}; {docking} holding drone(s) docking.");
        }

        /// <summary>Host, round end: despawns every drone now and clears the fleet.</summary>
        internal static void ResetRound()
        {
            _roundGeneration++;
            _recallGeneration++;
            int despawned = 0;
            if (CctvNetworkRole.IsServer())
            {
                ScratchDrones.Clear();
                ScratchDrones.AddRange(SecurityDroneAI.Live);
                for (int i = 0; i < ScratchDrones.Count; i++)
                {
                    SecurityDroneAI drone = ScratchDrones[i];
                    if (drone != null && TryDespawnNetworkObject(drone))
                        despawned++;
                }
                ScratchDrones.Clear();
            }

            bool hadState = Drones.Count > 0 || Model.LiveCount > 0 || Model.HoldDespawn;
            Drones.Clear();
            Model.Reset();
            if (despawned > 0 || hadState)
                Log($"Round reset: despawned {despawned} drone(s); fleet cleared.");
        }

        /// <summary>Every peer, on disconnect or scene teardown: forgets fleet state without network calls.</summary>
        internal static void Clear()
        {
            _roundGeneration++;
            _recallGeneration++;
            Drones.Clear();
            Model.Reset();
            foreach (ulong bayId in KnownBayIds)
                Model.RemoveBay(bayId);
            KnownBayIds.Clear();
        }

        // ------------------------------------------------------------------
        // Drone callbacks (host)
        // ------------------------------------------------------------------

        /// <summary>Host, from a drone's Start: registers a drone no dispatch launched (a debug spawn).</summary>
        internal static void AdoptUnmanaged(SecurityDroneAI drone)
        {
            if (!CctvNetworkRole.IsServer() || drone == null || !drone.IsSpawned || drone.IsServerInitialised)
                return;

            ulong id = drone.NetworkObjectId;
            Vector3 position = drone.transform.position;
            // #1741 X2: a drone that already has a home vent keeps it, so a re-registered fleet still sends it back there.
            int homeVent = drone.HomeVentIndex;
            Vector3 ventHome = default;
            if (homeVent >= 0 && !TryResolveVent(homeVent, out _, out ventHome, out _))
                homeVent = -1;
            SecurityDroneBay bay = homeVent >= 0 ? null : FindNearestBay(position);
            ulong bayId = bay != null ? bay.NetworkObjectId : 0UL;
            int maxAlive = SecurityDroneSettings.MaxAlive;
            int slot = Model.Adopt(id, bayId, ToPoint(position), maxAlive, homeVent);
            if (slot == 0)
            {
                Log($"Unmanaged drone #{id} has no free slot (live {Model.LiveCount}/{maxAlive}, queued {Model.QueuedCount}); despawning.");
                TryDespawnNetworkObject(drone);
                return;
            }

            ulong target = drone.ServerFindNearestVisiblePlayer(out Vector3 goal);
            Drones[id] = drone;
            drone.ServerInitialize(bay, slot, target, goal, launching: false, homeVent, ventHome);
            string home = homeVent >= 0 ? $"vent {homeVent}" : $"bay {(bay != null ? bayId.ToString() : "none")}";
            Log($"Adopted unmanaged drone #{id} as {SecurityDroneMath.FeedLabel(slot)}; home {home}, target {FormatPlayer(target)}.");
        }

        internal static void OnDroneGaveUp(SecurityDroneAI drone, string reason)
        {
            if (!CctvNetworkRole.IsServer() || drone == null)
                return;
            Model.MarkReturning(drone.DroneId);
            drone.ServerReturnHome();
            Log($"Drone #{drone.DroneId} ({drone.Label}) gave up: {reason}; returning home.");
        }

        internal static void OnDroneReachedHome(SecurityDroneAI drone)
        {
            if (!CctvNetworkRole.IsServer() || drone == null)
                return;
            DroneFleetAction action = Model.ReachedHome(drone.DroneId);
            if (action.Kind == DroneFleetActionKind.HoldAtBay)
            {
                drone.ServerHold();
                Log(drone.HomeVentIndex >= 0
                    ? $"Drone #{drone.DroneId} ({drone.Label}) holding at vent {drone.HomeVentIndex}."
                    : $"Drone #{drone.DroneId} ({drone.Label}) holding at bay {drone.HomeBayId}.");
                return;
            }
            // Despawn, or a drone the model no longer knows: dock it (a vent-homed drone despawns at its vent).
            // A busy bay leaves it at the launch point and it asks again next interval.
            TryDock(drone);
        }

        internal static void OnDroneDied(SecurityDroneAI drone)
        {
            if (!CctvNetworkRole.IsServer() || drone == null)
                return;
            int slot = drone.FeedSlot;
            Unregister(drone);
            Log($"Drone #{drone.DroneId} ({SecurityDroneMath.FeedLabel(slot)}) destroyed; slot freed (live {Model.LiveCount}).");
        }

        /// <summary>Every peer, from a drone's despawn or destroy: forgets it if the fleet tracked it.</summary>
        internal static void OnDroneRemoved(SecurityDroneAI drone)
        {
            if (drone == null)
                return;
            Unregister(drone);
        }

        /// <summary>Host: despawns one drone, logging why.</summary>
        internal static void DespawnDrone(SecurityDroneAI drone, string reason)
        {
            if (!CctvNetworkRole.IsServer() || drone == null)
                return;
            Unregister(drone);
            Log($"Drone #{drone.DroneId} ({SecurityDroneMath.FeedLabel(drone.FeedSlot)}) despawned: {reason}.");
            TryDespawnNetworkObject(drone);
        }

        /// <summary>
        /// Host: drops a Drone Core worth 40-80 at <paramref name="position"/>. It falls to the
        /// floor on every peer through vanilla's on-ground scrap fall, like the Butler's knife.
        /// </summary>
        internal static void SpawnDroneCore(Vector3 position)
        {
            if (!CctvNetworkRole.IsServer())
                return;
            GameObject prefab = SecurityDroneAssets.DroneCorePrefab;
            if (prefab == null || RoundManager.Instance == null)
            {
                Log("Drone Core not dropped: the item is not registered or no round is running.");
                return;
            }

            try
            {
                Quaternion rotation = Quaternion.Euler(0f, UnityEngine.Random.Range(0f, 360f), 0f);
                Transform parent = RoundManager.Instance.spawnedScrapContainer;
                GameObject core = parent != null
                    ? UnityEngine.Object.Instantiate(prefab, position, rotation, parent)
                    : UnityEngine.Object.Instantiate(prefab, position, rotation);
                core.GetComponent<NetworkObject>().Spawn();
                int value = UnityEngine.Random.Range(SecurityDroneMath.DroneCoreMinValue, SecurityDroneMath.DroneCoreMaxValue + 1);
                DroneCoreValueSync sync = core.GetComponent<DroneCoreValueSync>();
                if (sync != null)
                    sync.ServerSetValue(value);
                Log($"Drone Core dropped at {FormatPoint(position)} worth ${value}.");
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Drone Core drop failed: {e}");
            }
        }

        // ------------------------------------------------------------------
        // Internals
        // ------------------------------------------------------------------

        private static bool ExecuteLaunch(DroneFleetAction action, ulong targetPlayerIndex, Vector3 goal, bool investigation = false)
        {
            int slot = action.Slot;
            SecurityDroneBay bay = FindBay(action.BayId);
            if (bay == null)
            {
                Model.CancelLaunch(slot);
                Log($"Launch from bay {action.BayId} cancelled: the bay is gone.");
                return false;
            }

            int round = _roundGeneration;
            int recall = _recallGeneration;
            bool started = bay.ServerRunSequence(
                SecurityDroneMath.BayOpenLeadSeconds,
                () =>
                {
                    if (!SpawnFromBay(bay, slot, targetPlayerIndex, goal, round, recall) && investigation &&
                        round == _roundGeneration && recall == _recallGeneration && CctvNetworkRole.IsServer())
                        SecurityTripDirector.IncidentCue(goal, alert: false);
                },
                SecurityDroneMath.BayCloseDelaySeconds);
            if (!started)
            {
                Model.CancelLaunch(slot);
                Log($"Launch from bay {action.BayId} cancelled: the bay could not run its sequence.");
            }
            return started;
        }

        private static bool SpawnFromBay(SecurityDroneBay bay, int slot, ulong targetPlayerIndex, Vector3 goal, int round, int recall)
        {
            // A reset already dropped the reservation with the rest of the model.
            if (round != _roundGeneration)
                return false;
            if (recall != _recallGeneration)
            {
                Model.CancelLaunch(slot);
                Log($"Launch of {SecurityDroneMath.FeedLabel(slot)} cancelled by a recall.");
                return false;
            }
            if (!CctvNetworkRole.IsServer() || bay == null || RoundManager.Instance == null || SecurityDroneAssets.DroneEnemyType == null)
            {
                Model.CancelLaunch(slot);
                return false;
            }

            try
            {
                Transform anchor = bay.LaunchAnchor;
                Vector3 spawn = anchor.position;
                Vector3 outward = anchor.forward;
                outward.y = 0f;
                float yaw = outward.sqrMagnitude > 1e-4f ? Quaternion.LookRotation(outward).eulerAngles.y : anchor.eulerAngles.y;
                NetworkObjectReference reference = RoundManager.Instance.SpawnEnemyGameObject(spawn, yaw, -1, SecurityDroneAssets.DroneEnemyType);
                if (!reference.TryGet(out NetworkObject networkObject) || networkObject == null)
                {
                    Model.CancelLaunch(slot);
                    Log($"Launch of {SecurityDroneMath.FeedLabel(slot)} from bay {bay.NetworkObjectId} failed: no spawned object.");
                    return false;
                }

                SecurityDroneAI drone = networkObject.GetComponent<SecurityDroneAI>();
                if (drone == null)
                {
                    networkObject.Despawn(true);
                    Model.CancelLaunch(slot);
                    Log($"Launch of {SecurityDroneMath.FeedLabel(slot)} from bay {bay.NetworkObjectId} failed: no SecurityDroneAI.");
                    return false;
                }

                ulong id = networkObject.NetworkObjectId;
                Model.CompleteLaunch(slot, id, bay.NetworkObjectId, ToPoint(spawn));
                Drones[id] = drone;
                drone.ServerInitialize(bay, slot, targetPlayerIndex, goal, launching: true);
                Log($"Launched drone #{id} as {SecurityDroneMath.FeedLabel(slot)} from bay {bay.NetworkObjectId} toward player {FormatPlayer(targetPlayerIndex)} at {FormatPoint(goal)}.");
                return true;
            }
            catch (Exception e)
            {
                Model.CancelLaunch(slot);
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Launch of {SecurityDroneMath.FeedLabel(slot)} failed: {e}");
                return false;
            }
        }

        // #1741 X2: host only. RoundManager.SpawnEnemyGameObject is the NGO spawn every peer receives; the vent plays its
        // vanilla open through EnemyVent.OpenVentClientRpc. No open lead: a vanilla vent opens as its enemy spawns.
        private static bool ExecuteVentLaunch(DroneFleetAction action, ulong targetPlayerIndex, Vector3 goal, string request, int maxAlive)
        {
            int slot = action.Slot;
            int ventIndex = action.VentIndex;
            if (!TryResolveVent(ventIndex, out EnemyVent vent, out Vector3 spawn, out float yaw))
            {
                Model.CancelLaunch(slot);
                Log($"{request} -> vent {ventIndex} cancelled: the vent or its floor node is gone.");
                return false;
            }

            Log($"{request} -> vent {ventIndex} at {FormatPoint(spawn)} as {SecurityDroneMath.FeedLabel(slot)} (live {Model.LiveCount}/{maxAlive}).");
            try
            {
                bool ventWasFree = !vent.occupied;
                NetworkObjectReference reference = RoundManager.Instance.SpawnEnemyGameObject(spawn, yaw, -1, SecurityDroneAssets.DroneEnemyType);
                if (!reference.TryGet(out NetworkObject networkObject) || networkObject == null)
                {
                    Model.CancelLaunch(slot);
                    Log($"Launch of {SecurityDroneMath.FeedLabel(slot)} from vent {ventIndex} failed: no spawned object.");
                    return false;
                }

                SecurityDroneAI drone = networkObject.GetComponent<SecurityDroneAI>();
                if (drone == null)
                {
                    networkObject.Despawn(true);
                    Model.CancelLaunch(slot);
                    Log($"Launch of {SecurityDroneMath.FeedLabel(slot)} from vent {ventIndex} failed: no SecurityDroneAI.");
                    return false;
                }

                // OpenVentClientRpc clears occupied, which would cancel the vanilla spawn an occupied vent is holding.
                if (ventWasFree)
                    vent.OpenVentClientRpc();
                else
                    Log($"Vent {ventIndex} holds a pending vanilla spawn; not playing its open.");

                ulong id = networkObject.NetworkObjectId;
                Model.CompleteLaunch(slot, id, 0UL, ToPoint(spawn), ventIndex);
                Drones[id] = drone;
                drone.ServerInitialize(null, slot, targetPlayerIndex, goal, launching: true, ventIndex, spawn);
                Log($"Launched drone #{id} as {SecurityDroneMath.FeedLabel(slot)} from vent {ventIndex} toward player {FormatPlayer(targetPlayerIndex)} at {FormatPoint(goal)}.");
                return true;
            }
            catch (Exception e)
            {
                Model.CancelLaunch(slot);
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Launch of {SecurityDroneMath.FeedLabel(slot)} from vent {ventIndex} failed: {e}");
                return false;
            }
        }

        private static bool TryDock(SecurityDroneAI drone)
        {
            // A vent has no dock sequence: the drone despawns at its hover point.
            if (drone.HomeVentIndex >= 0)
            {
                DespawnDrone(drone, $"back at vent {drone.HomeVentIndex}");
                return true;
            }

            SecurityDroneBay bay = drone.HomeBay;
            if (bay == null || !bay.IsSpawned)
            {
                DespawnDrone(drone, "home with no usable bay");
                return true;
            }

            bool started = bay.ServerRunSequence(
                SecurityDroneMath.BayOpenLeadSeconds,
                () => FinishDock(drone),
                SecurityDroneMath.BayCloseDelaySeconds);
            if (!started)
                return false;
            drone.ServerBeginDock();
            Log($"Drone #{drone.DroneId} ({drone.Label}) docking into bay {bay.NetworkObjectId}.");
            return true;
        }

        private static void FinishDock(SecurityDroneAI drone)
        {
            // A dispatch during the open lead re-armed the drone; it flies off instead.
            if (drone == null || !drone.IsSpawned || drone.IsDead || drone.ServerState != DroneState.Docking)
                return;
            DespawnDrone(drone, "docked");
        }

        private static void Unregister(SecurityDroneAI drone)
        {
            ulong id = drone.DroneId;
            if (Drones.TryGetValue(id, out SecurityDroneAI known) && ReferenceEquals(known, drone))
            {
                Drones.Remove(id);
                Model.RemoveDrone(id);
            }
        }

        private static bool TryDespawnNetworkObject(SecurityDroneAI drone)
        {
            NetworkObject networkObject = drone.NetworkObject;
            if (networkObject == null || !networkObject.IsSpawned)
                return false;
            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening)
                return false;
            networkObject.Despawn(true);
            return true;
        }

        private static void RefreshModel()
        {
            SeenBayIds.Clear();
            IReadOnlyList<SecurityDroneBay> bays = SecurityDroneBay.Live;
            for (int i = 0; i < bays.Count; i++)
            {
                SecurityDroneBay bay = bays[i];
                if (bay == null || !bay.IsSpawned)
                    continue;
                ulong id = bay.NetworkObjectId;
                Model.SetBay(id, ToPoint(bay.LaunchPoint), bay.ServerBusy);
                SeenBayIds.Add(id);
            }
            foreach (ulong known in KnownBayIds)
            {
                if (!SeenBayIds.Contains(known))
                    Model.RemoveBay(known);
            }
            KnownBayIds.Clear();
            KnownBayIds.UnionWith(SeenBayIds);

            ScratchIds.Clear();
            foreach (KeyValuePair<ulong, SecurityDroneAI> entry in Drones)
            {
                SecurityDroneAI drone = entry.Value;
                if (drone == null || !drone.IsSpawned || drone.IsDead)
                    ScratchIds.Add(entry.Key);
                else
                    Model.UpdateDrone(entry.Key, ToPoint(drone.transform.position));
            }
            for (int i = 0; i < ScratchIds.Count; i++)
            {
                Drones.Remove(ScratchIds[i]);
                Model.RemoveDrone(ScratchIds[i]);
            }
            ScratchIds.Clear();
        }

        // Registers every vent with a floor node under its RoundManager.allEnemyVents index; returns that array's length.
        private static int RefreshVents()
        {
            Model.ClearVents();
            RoundManager round = RoundManager.Instance;
            EnemyVent[] vents = round != null ? round.allEnemyVents : null;
            if (vents == null)
                return 0;
            for (int i = 0; i < vents.Length; i++)
            {
                EnemyVent vent = vents[i];
                if (vent != null && vent.floorNode != null)
                    Model.SetVent(i, ToPoint(vent.floorNode.position));
            }
            return vents.Length;
        }

        private static string DescribeMissingVents(int ventsInRound)
        {
            return ventsInRound == 0
                ? " RoundManager.allEnemyVents is empty."
                : $" None of the {ventsInRound} vent(s) in RoundManager.allEnemyVents has a floor node.";
        }

        // The model's vent cost: the NavMesh path length from the trip point to the vent's floor node, or the straight
        // line when either end is off the NavMesh or the path is not complete.
        private static float ComputeVentCost(int ventIndex)
        {
            RoundManager round = RoundManager.Instance;
            EnemyVent[] vents = round != null ? round.allEnemyVents : null;
            if (vents == null || ventIndex < 0 || ventIndex >= vents.Length || vents[ventIndex] == null || vents[ventIndex].floorNode == null)
                return float.PositiveInfinity;

            Vector3 from = _ventCostFrom;
            Vector3 to = vents[ventIndex].floorNode.position;
            float straight = Vector3.Distance(from, to);
            if (!NavMesh.SamplePosition(from, out NavMeshHit fromHit, VentNavSampleMeters, NavMesh.AllAreas)
                || !NavMesh.SamplePosition(to, out NavMeshHit toHit, VentNavSampleMeters, NavMesh.AllAreas))
                return straight;

            if (_ventPath == null)
                _ventPath = new NavMeshPath();
            if (!NavMesh.CalculatePath(fromHit.position, toHit.position, NavMesh.AllAreas, _ventPath)
                || _ventPath.status != NavMeshPathStatus.PathComplete)
                return straight;

            Vector3[] corners = VentPathCorners;
            int count = _ventPath.GetCornersNonAlloc(corners);
            if (count >= corners.Length)
            {
                // The buffer may have cut the path short; read every corner instead.
                corners = _ventPath.corners;
                count = corners.Length;
            }
            float length = 0f;
            for (int i = 1; i < count; i++)
                length += Vector3.Distance(corners[i - 1], corners[i]);
            return length;
        }

        // The vent's spawn and home point: 0.6 m into the room from its floor node (away from the vent, else along the
        // floor node's forward, else no offset) at hover height, facing into the room.
        private static bool TryResolveVent(int ventIndex, out EnemyVent vent, out Vector3 hoverPoint, out float yaw)
        {
            vent = null;
            hoverPoint = default;
            yaw = 0f;
            RoundManager round = RoundManager.Instance;
            EnemyVent[] vents = round != null ? round.allEnemyVents : null;
            if (vents == null || ventIndex < 0 || ventIndex >= vents.Length)
                return false;
            EnemyVent candidate = vents[ventIndex];
            if (candidate == null || candidate.floorNode == null)
                return false;

            Transform floorNode = candidate.floorNode;
            Vector3 intoRoom = floorNode.position - candidate.transform.position;
            intoRoom.y = 0f;
            if (intoRoom.sqrMagnitude < 1e-4f)
            {
                intoRoom = floorNode.forward;
                intoRoom.y = 0f;
            }

            Vector3 floor = floorNode.position;
            if (intoRoom.sqrMagnitude < 1e-4f)
            {
                yaw = floorNode.eulerAngles.y;
            }
            else
            {
                intoRoom.Normalize();
                floor += intoRoom * VentIntoRoomMeters;
                yaw = Quaternion.LookRotation(intoRoom).eulerAngles.y;
            }

            vent = candidate;
            hoverPoint = floor + Vector3.up * SecurityDroneMath.HoverHeightMeters;
            return true;
        }

        private static SecurityDroneBay FindBay(ulong bayId)
        {
            IReadOnlyList<SecurityDroneBay> bays = SecurityDroneBay.Live;
            for (int i = 0; i < bays.Count; i++)
            {
                SecurityDroneBay bay = bays[i];
                if (bay != null && bay.IsSpawned && bay.NetworkObjectId == bayId)
                    return bay;
            }
            return null;
        }

        private static SecurityDroneBay FindNearestBay(Vector3 position)
        {
            SecurityDroneBay best = null;
            float bestDistance = float.PositiveInfinity;
            IReadOnlyList<SecurityDroneBay> bays = SecurityDroneBay.Live;
            for (int i = 0; i < bays.Count; i++)
            {
                SecurityDroneBay bay = bays[i];
                if (bay == null || !bay.IsSpawned)
                    continue;
                float distance = (bay.LaunchPoint - position).sqrMagnitude;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = bay;
                }
            }
            return best;
        }

        private static FleetPoint ToPoint(Vector3 position)
        {
            return new FleetPoint(position.x, position.y, position.z);
        }

        private static string FormatPoint(Vector3 position)
        {
            return $"({position.x:0.0}, {position.y:0.0}, {position.z:0.0})";
        }

        private static string FormatPlayer(ulong playerIndex)
        {
            return playerIndex == SecurityDroneAI.NoTarget ? "none" : playerIndex.ToString();
        }

        private static void Log(string message)
        {
            SurveillanceBootstrap.Log?.LogInfo("[SecurityDrone] " + message);
        }
    }
}
