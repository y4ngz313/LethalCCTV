using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Security.Drone
{
    internal readonly struct FleetPoint
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public FleetPoint(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static float Distance(FleetPoint a, FleetPoint b)
        {
            float x = a.X - b.X;
            float y = a.Y - b.Y;
            float z = a.Z - b.Z;
            return (float)Math.Sqrt(x * x + y * y + z * z);
        }
    }

    internal enum DroneFleetActionKind
    {
        None,
        Launch,
        Retarget,
        ReturnHome,
        Despawn,
        HoldAtBay,
        Queued,
        // No bay could serve: launch from the vanilla EnemyVent at VentIndex.
        LaunchFromVent
    }

    internal readonly struct DroneFleetAction
    {
        public readonly DroneFleetActionKind Kind;
        public readonly ulong BayId;
        public readonly ulong DroneId;
        public readonly int Slot;
        public readonly ulong TargetClientId;
        public readonly FleetPoint Goal;
        // Stored plus one so default(DroneFleetAction) reads VentIndex -1.
        private readonly int _ventIndexPlusOne;

        public DroneFleetAction(DroneFleetActionKind kind, ulong bayId, ulong droneId, int slot, ulong targetClientId, FleetPoint goal, int ventIndex = -1)
        {
            Kind = kind;
            BayId = bayId;
            DroneId = droneId;
            Slot = slot;
            TargetClientId = targetClientId;
            Goal = goal;
            _ventIndexPlusOne = ventIndex < 0 ? 0 : ventIndex + 1;
        }

        /// <summary>The RoundManager.allEnemyVents index this action launches from or homes at; -1 when not a vent.</summary>
        public int VentIndex => _ventIndexPlusOne - 1;
    }

    internal sealed class SecurityDroneFleetModel
    {
        /// <summary>Whether a dispatch result sends a drone toward the trip: launched, redirected or queued.</summary>
        internal static bool SendsDrone(DroneFleetActionKind kind) => kind != DroneFleetActionKind.None;

        private struct BayState
        {
            public ulong Id;
            public FleetPoint Position;
            public bool Busy;
        }

        private struct DroneState
        {
            public ulong Id;
            public ulong HomeBayId;
            // RoundManager.allEnemyVents index of a vent-launched drone's home; -1 for a bay home.
            public int HomeVentIndex;
            public FleetPoint Position;
            public int Slot;
            public bool Returning;
            public bool Holding;
            // The player the drone was last sent after; NoTarget for an adopted drone.
            public ulong Target;
        }

        private struct VentState
        {
            public int Index;
            public FleetPoint Position;
        }

        private readonly List<BayState> _bays = new List<BayState>();
        // Keyed by the vent's index in RoundManager.allEnemyVents.
        private readonly List<VentState> _vents = new List<VentState>();
        private readonly List<DroneState> _drones = new List<DroneState>();
        // A reserved slot without a live drone is a pending launch.
        private readonly HashSet<int> _occupiedSlots = new HashSet<int>();
        private readonly Dictionary<int, ulong> _pendingTargets = new Dictionary<int, ulong>();
        private const ulong NoTarget = ulong.MaxValue;
        /// <summary>How long a queued dispatch waits for a free bay before it expires.</summary>
        public const float QueuedDispatchExpirySeconds = 20f;

        // A dispatch waits here when it could not launch, no live drone chases that player, no idle drone exists, and live + pending + queued is under max alive.
        private struct QueuedDispatch
        {
            public ulong TargetClientId;
            public FleetPoint Position;
            public double Time;
            public string Context;
        }

        private readonly List<QueuedDispatch> _queue = new List<QueuedDispatch>();

        public bool HoldDespawn { get; private set; }
        public int LiveCount => _occupiedSlots.Count;
        public int QueuedCount => _queue.Count;
        public int VentCount => _vents.Count;

        public void SetBay(ulong bayId, FleetPoint position, bool busy)
        {
            var bay = new BayState { Id = bayId, Position = position, Busy = busy };
            for (int i = 0; i < _bays.Count; i++)
            {
                if (_bays[i].Id != bayId)
                    continue;
                _bays[i] = bay;
                return;
            }
            _bays.Add(bay);
        }

        public void RemoveBay(ulong bayId)
        {
            for (int i = 0; i < _bays.Count; i++)
            {
                if (_bays[i].Id != bayId)
                    continue;
                _bays.RemoveAt(i);
                return;
            }
        }

        public void SetVent(int ventIndex, FleetPoint position)
        {
            var vent = new VentState { Index = ventIndex, Position = position };
            for (int i = 0; i < _vents.Count; i++)
            {
                if (_vents[i].Index != ventIndex)
                    continue;
                _vents[i] = vent;
                return;
            }
            _vents.Add(vent);
        }

        public void ClearVents()
        {
            _vents.Clear();
        }

        public void UpdateDrone(ulong droneId, FleetPoint position)
        {
            int index = FindDrone(droneId);
            if (index < 0)
                return;
            DroneState drone = _drones[index];
            drone.Position = position;
            _drones[index] = drone;
        }

        // Order: (1) launch from a free bay while a slot is free; (2) retarget the live drone already chasing this player (not
        // returning or holding); (3) retarget the nearest idle drone (returning or holding) and re-arm it; (4) queue while live +
        // pending + queued < max alive and a bay exists; (5) launch from the cheapest vent while live + pending + queued < max
        // alive (the queue's own admission, so a vent never takes capacity a queued request holds), which in practice serves an
        // interior with no bay: with bays present a busy bay queues the request and a full queue means the cap is spoken for;
        // (6) retarget the nearest live drone;
        // (7) nothing.
        // now is the host clock in seconds; it only orders and expires queued requests. context rides with a queued request for its replay log.
        // ventCost prices a vent by its index (lower wins, ties to the lower index); null is the straight line from position.
        // It is only called when step 5 is reached.
        public DroneFleetAction Dispatch(ulong targetClientId, FleetPoint position, int maxAlive, double now = 0d, string context = null,
            Func<int, float> ventCost = null, bool investigation = false)
        {
            // Investigations redirect a single drone and never promise a queued launch.
            if (investigation)
                maxAlive = 1;
            if (TryLaunch(targetClientId, position, maxAlive, out DroneFleetAction launch))
            {
                RemoveQueued(targetClientId);
                return launch;
            }

            int chasing = FindNearestDrone(position, targetClientId, DroneMatch.Chasing);
            if (chasing >= 0)
                return Retarget(chasing, targetClientId, position);

            int idle = FindNearestDrone(position, targetClientId, DroneMatch.Idle);
            if (idle >= 0)
                return Retarget(idle, targetClientId, position);

            DroneFleetAction queued = investigation ? default : TryQueue(targetClientId, position, maxAlive, now, context);
            if (queued.Kind == DroneFleetActionKind.Queued)
                return queued;

            if (TryLaunchFromVent(targetClientId, position, maxAlive, ventCost, out DroneFleetAction ventLaunch))
                return ventLaunch;

            int nearest = FindNearestDrone(position, targetClientId, DroneMatch.Any);
            if (nearest < 0)
                return default;
            return Retarget(nearest, targetClientId, position);
        }

        private enum DroneMatch
        {
            Any,
            // Flying at the target player: not returning, not holding.
            Chasing,
            // Returning or holding: no current chase.
            Idle
        }

        private int FindNearestDrone(FleetPoint position, ulong targetClientId, DroneMatch match)
        {
            int nearestDrone = -1;
            float nearestDroneDistance = float.PositiveInfinity;
            for (int i = 0; i < _drones.Count; i++)
            {
                DroneState drone = _drones[i];
                if (match == DroneMatch.Chasing && (drone.Target != targetClientId || drone.Returning || drone.Holding))
                    continue;
                if (match == DroneMatch.Idle && !drone.Returning && !drone.Holding)
                    continue;
                float distance = FleetPoint.Distance(drone.Position, position);
                if (nearestDrone < 0 || distance < nearestDroneDistance ||
                    (distance == nearestDroneDistance && drone.Id < _drones[nearestDrone].Id))
                {
                    nearestDrone = i;
                    nearestDroneDistance = distance;
                }
            }
            return nearestDrone;
        }

        private DroneFleetAction Retarget(int droneIndex, ulong targetClientId, FleetPoint position)
        {
            RemoveQueued(targetClientId);
            DroneState target = _drones[droneIndex];
            target.Returning = false;
            target.Holding = false;
            target.Target = targetClientId;
            _drones[droneIndex] = target;
            return new DroneFleetAction(DroneFleetActionKind.Retarget, 0, target.Id, 0, targetClientId, position);
        }

        /// <summary>
        /// Called when a bay frees: drops queued requests older than <paramref name="expirySeconds"/>, then launches
        /// the oldest remaining one through the same bay and slot rules as <see cref="Dispatch"/>. Returns default
        /// (and keeps the queue) when it cannot launch yet.
        /// </summary>
        public DroneFleetAction Replay(double now, float expirySeconds, int maxAlive, out string context)
        {
            context = null;
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (now - _queue[i].Time > expirySeconds)
                    _queue.RemoveAt(i);
            }
            if (_queue.Count == 0)
                return default;

            // Free bays and slots do not depend on the request, so if the oldest cannot launch none can.
            QueuedDispatch oldest = _queue[0];
            if (!TryLaunch(oldest.TargetClientId, oldest.Position, maxAlive, out DroneFleetAction launch))
                return default;
            _queue.RemoveAt(0);
            context = oldest.Context;
            return launch;
        }

        private bool TryLaunch(ulong targetClientId, FleetPoint position, int maxAlive, out DroneFleetAction action)
        {
            action = default;
            if (LiveCount >= maxAlive)
                return false;

            int nearestBay = -1;
            float nearestDistance = float.PositiveInfinity;
            for (int i = 0; i < _bays.Count; i++)
            {
                BayState bay = _bays[i];
                if (bay.Busy)
                    continue;
                float distance = FleetPoint.Distance(bay.Position, position);
                if (nearestBay < 0 || distance < nearestDistance ||
                    (distance == nearestDistance && bay.Id < _bays[nearestBay].Id))
                {
                    nearestBay = i;
                    nearestDistance = distance;
                }
            }
            if (nearestBay < 0)
                return false;

            int slot = SecurityDroneMath.AcquireSlot(_occupiedSlots, maxAlive);
            if (slot == 0)
                return false;

            _occupiedSlots.Add(slot);
            _pendingTargets[slot] = targetClientId;
            action = new DroneFleetAction(DroneFleetActionKind.Launch, _bays[nearestBay].Id, 0, slot, targetClientId, position);
            return true;
        }

        // Queues only when a bay exists to wait for. One entry per target; a repeat trip refreshes it.
        private DroneFleetAction TryQueue(ulong targetClientId, FleetPoint position, int maxAlive, double now, string context)
        {
            if (_bays.Count == 0)
                return default;

            for (int i = 0; i < _queue.Count; i++)
            {
                if (_queue[i].TargetClientId != targetClientId)
                    continue;
                _queue[i] = new QueuedDispatch { TargetClientId = targetClientId, Position = position, Time = now, Context = context };
                return new DroneFleetAction(DroneFleetActionKind.Queued, 0, 0, 0, targetClientId, position);
            }

            if (LiveCount + _queue.Count >= maxAlive)
                return default;

            _queue.Add(new QueuedDispatch { TargetClientId = targetClientId, Position = position, Time = now, Context = context });
            return new DroneFleetAction(DroneFleetActionKind.Queued, 0, 0, 0, targetClientId, position);
        }

        // Reserves a slot and the pending target exactly as a bay launch does. Admits on the same LiveCount + QueuedCount
        // bound as TryQueue, so a vent launch cannot overcommit past capacity already reserved by queued requests
        // (which could then never replay).
        private bool TryLaunchFromVent(ulong targetClientId, FleetPoint position, int maxAlive, Func<int, float> ventCost, out DroneFleetAction action)
        {
            action = default;
            if (_vents.Count == 0 || LiveCount + _queue.Count >= maxAlive)
                return false;

            int slot = SecurityDroneMath.AcquireSlot(_occupiedSlots, maxAlive);
            if (slot == 0)
                return false;

            int cheapestVent = -1;
            float cheapestCost = float.PositiveInfinity;
            for (int i = 0; i < _vents.Count; i++)
            {
                VentState vent = _vents[i];
                float cost = ventCost != null ? ventCost(vent.Index) : FleetPoint.Distance(vent.Position, position);
                if (float.IsNaN(cost))
                    cost = float.PositiveInfinity;
                if (cheapestVent < 0 || cost < cheapestCost ||
                    (cost == cheapestCost && vent.Index < _vents[cheapestVent].Index))
                {
                    cheapestVent = i;
                    cheapestCost = cost;
                }
            }

            RemoveQueued(targetClientId);
            _occupiedSlots.Add(slot);
            _pendingTargets[slot] = targetClientId;
            action = new DroneFleetAction(DroneFleetActionKind.LaunchFromVent, 0, 0, slot, targetClientId, position, _vents[cheapestVent].Index);
            return true;
        }

        private void RemoveQueued(ulong targetClientId)
        {
            for (int i = 0; i < _queue.Count; i++)
            {
                if (_queue[i].TargetClientId != targetClientId)
                    continue;
                _queue.RemoveAt(i);
                return;
            }
        }

        // homeVentIndex is the RoundManager.allEnemyVents index a vent-launched drone returns to; -1 for a bay home.
        public void CompleteLaunch(int slot, ulong droneId, ulong homeBayId, FleetPoint position, int homeVentIndex = -1)
        {
            if (!_occupiedSlots.Contains(slot))
                return;

            for (int i = 0; i < _drones.Count; i++)
            {
                if (_drones[i].Slot == slot || _drones[i].Id == droneId)
                    return;
            }

            _pendingTargets.TryGetValue(slot, out ulong pendingTarget);
            if (!_pendingTargets.Remove(slot))
                pendingTarget = NoTarget;
            InsertDrone(new DroneState
            {
                Id = droneId,
                HomeBayId = homeBayId,
                HomeVentIndex = homeVentIndex < 0 ? -1 : homeVentIndex,
                Position = position,
                Slot = slot,
                Target = pendingTarget
            });
        }

        // Registers a drone that never went through Dispatch (e.g. a debug spawn) as live.
        // An already registered drone keeps its slot.
        public int Adopt(ulong droneId, ulong homeBayId, FleetPoint position, int maxAlive, int homeVentIndex = -1)
        {
            int known = FindDrone(droneId);
            if (known >= 0)
                return _drones[known].Slot;
            if (LiveCount + _queue.Count >= maxAlive)
                return 0;

            int slot = SecurityDroneMath.AcquireSlot(_occupiedSlots, maxAlive);
            if (slot == 0)
                return 0;

            _occupiedSlots.Add(slot);
            InsertDrone(new DroneState
            {
                Id = droneId,
                HomeBayId = homeBayId,
                HomeVentIndex = homeVentIndex < 0 ? -1 : homeVentIndex,
                Position = position,
                Slot = slot,
                Target = NoTarget
            });
            return slot;
        }

        public void CancelLaunch(int slot)
        {
            for (int i = 0; i < _drones.Count; i++)
            {
                if (_drones[i].Slot == slot)
                    return;
            }
            _occupiedSlots.Remove(slot);
            _pendingTargets.Remove(slot);
        }

        public List<DroneFleetAction> RecallAll()
        {
            _queue.Clear();
            var actions = new List<DroneFleetAction>(_drones.Count);
            for (int i = 0; i < _drones.Count; i++)
            {
                DroneState drone = _drones[i];
                if (drone.Returning || drone.Holding)
                    continue;
                drone.Returning = true;
                _drones[i] = drone;
                actions.Add(new DroneFleetAction(DroneFleetActionKind.ReturnHome, drone.HomeBayId, drone.Id, 0, 0, default, drone.HomeVentIndex));
            }
            return actions;
        }

        public DroneFleetAction ReachedHome(ulong droneId)
        {
            int index = FindDrone(droneId);
            if (index < 0)
                return default;
            DroneState drone = _drones[index];
            drone.Returning = false;
            drone.Holding = true;
            _drones[index] = drone;
            DroneFleetActionKind kind = HoldDespawn ? DroneFleetActionKind.HoldAtBay : DroneFleetActionKind.Despawn;
            return new DroneFleetAction(kind, drone.HomeBayId, drone.Id, 0, 0, default, drone.HomeVentIndex);
        }

        public List<DroneFleetAction> SetHoldDespawn(bool hold)
        {
            HoldDespawn = hold;
            var actions = new List<DroneFleetAction>();
            if (hold)
                return actions;
            for (int i = 0; i < _drones.Count; i++)
            {
                DroneState drone = _drones[i];
                if (drone.Holding)
                    actions.Add(new DroneFleetAction(DroneFleetActionKind.Despawn, drone.HomeBayId, drone.Id, 0, 0, default, drone.HomeVentIndex));
            }
            return actions;
        }

        public void MarkReturning(ulong droneId)
        {
            int index = FindDrone(droneId);
            if (index < 0)
                return;
            DroneState drone = _drones[index];
            drone.Returning = true;
            drone.Holding = false;
            _drones[index] = drone;
        }

        public void RemoveDrone(ulong droneId)
        {
            int index = FindDrone(droneId);
            if (index < 0)
                return;
            _occupiedSlots.Remove(_drones[index].Slot);
            _drones.RemoveAt(index);
        }

        public int SlotOf(ulong droneId)
        {
            int index = FindDrone(droneId);
            return index >= 0 ? _drones[index].Slot : 0;
        }

        public ulong HomeBayOf(ulong droneId)
        {
            int index = FindDrone(droneId);
            return index >= 0 ? _drones[index].HomeBayId : 0UL;
        }

        /// <summary>The vent a vent-launched drone returns to; -1 for a bay-homed or unknown drone.</summary>
        public int HomeVentOf(ulong droneId)
        {
            int index = FindDrone(droneId);
            return index >= 0 ? _drones[index].HomeVentIndex : -1;
        }

        public bool IsHolding(ulong droneId)
        {
            int index = FindDrone(droneId);
            return index >= 0 && _drones[index].Holding;
        }

        public bool IsReturning(ulong droneId)
        {
            int index = FindDrone(droneId);
            return index >= 0 && _drones[index].Returning;
        }

        public void Reset()
        {
            _queue.Clear();
            _drones.Clear();
            _occupiedSlots.Clear();
            _pendingTargets.Clear();
            _vents.Clear();
            HoldDespawn = false;
        }

        private int FindDrone(ulong droneId)
        {
            for (int i = 0; i < _drones.Count; i++)
            {
                if (_drones[i].Id == droneId)
                    return i;
            }
            return -1;
        }

        // Keep command batches ordered by network id, independent of launch completion order.
        private void InsertDrone(DroneState drone)
        {
            int insertIndex = 0;
            while (insertIndex < _drones.Count && _drones[insertIndex].Id < drone.Id)
                insertIndex++;
            _drones.Insert(insertIndex, drone);
        }
    }
}
