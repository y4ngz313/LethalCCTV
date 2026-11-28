using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Read-only view of one hierarchy node for <see cref="CctvHudDimPrewarm"/>. Implemented
    /// by a struct so the generic walk is specialised per node type and production calls
    /// allocate no delegate.
    /// </summary>
    internal interface ICctvHudNameNodeAdapter<TNode>
    {
        /// <summary>True for a missing or destroyed node; the walk stops there.</summary>
        bool IsNull(TNode node);
        string GetName(TNode node);
        TNode GetParent(TNode node);
        /// <summary>Stable per-node key for the memo (Unity: the instance id).</summary>
        int GetKey(TNode node);
    }

    /// <summary>
    /// The focus HUD named-chrome token match. It walks ancestor-or-self names instead of
    /// building a transform path string per Graphic. No token contains '/', so "the path
    /// contains a token" is exactly "some ancestor-or-self name contains a token" over the
    /// same extent the path would cover: the node, then each parent until a missing or
    /// destroyed one. Tokens must be non-empty and free of '/' for that equality to hold.
    /// </summary>
    internal static class CctvHudDimPrewarm
    {
        /// <summary>
        /// True when the node or any ancestor has a name containing one of
        /// <paramref name="tokens"/> (OrdinalIgnoreCase). <paramref name="memo"/> is
        /// optional; when given it maps node key to the answer for that node, so siblings
        /// sharing ancestors read each ancestor name once per scan. The caller owns the
        /// memo and clears it whenever names or parents may have changed.
        /// </summary>
        internal static bool AnyAncestorNameContainsToken<TNode, TAdapter>(
            TNode node, string[] tokens, TAdapter adapter, Dictionary<int, bool> memo)
            where TAdapter : struct, ICctvHudNameNodeAdapter<TNode>
        {
            bool result = false;
            bool stopped = false;
            int stopKey = 0;
            TNode current = node;
            while (!adapter.IsNull(current))
            {
                int key = adapter.GetKey(current);
                if (memo != null && memo.TryGetValue(key, out bool known))
                {
                    result = known;
                    stopped = true;
                    stopKey = key;
                    break;
                }

                if (NameContainsAnyToken(adapter.GetName(current), tokens))
                {
                    result = true;
                    stopped = true;
                    stopKey = key;
                    break;
                }

                current = adapter.GetParent(current);
            }

            if (memo == null)
                return result;

            // Every node walked below the stop shares the stop's answer: none of their own
            // names matched. A second walk (parent reads only, no names) records them, so
            // the memo needs no scratch list.
            TNode walk = node;
            while (!adapter.IsNull(walk))
            {
                int key = adapter.GetKey(walk);
                memo[key] = result;
                if (stopped && key == stopKey)
                    break;
                walk = adapter.GetParent(walk);
            }

            return result;
        }

        private static bool NameContainsAnyToken(string name, string[] tokens)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            for (int i = 0; i < tokens.Length; i++)
            {
                if (name.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }
    }

    /// <summary>Monotonic clock for <see cref="CctvHudScanJob{TCandidate}"/>; an interface
    /// so the regression suite drives the budget without a per-call delegate.</summary>
    internal interface ICctvHudScanClock
    {
        long Timestamp { get; }
        long Frequency { get; }
    }

    internal sealed class CctvHudScanStopwatchClock : ICctvHudScanClock
    {
        internal static readonly CctvHudScanStopwatchClock Instance = new CctvHudScanStopwatchClock();

        private CctvHudScanStopwatchClock() { }

        public long Timestamp => Stopwatch.GetTimestamp();
        public long Frequency => Stopwatch.Frequency;
    }

    /// <summary>
    /// Receives the finished candidate list one candidate at a time: the replay
    /// can add components (CanvasGroup), so the job slices it under the same per-frame
    /// budget as the scan. <see cref="BeginReplay"/> opens it, <see cref="Replay"/> is called
    /// once per staged candidate in visit order, and exactly one of
    /// <see cref="CompleteReplay"/> (all candidates replayed) or <see cref="AbortReplay"/>
    /// (the pass was abandoned or threw after <see cref="BeginReplay"/>) closes it.
    /// <see cref="AbortReplay"/> must undo everything the replay registered so an abandoned
    /// pass leaves no half-published targets behind.
    /// </summary>
    internal interface ICctvHudScanSink<TCandidate>
    {
        void BeginReplay();
        void Replay(TCandidate candidate);
        void CompleteReplay();
        void AbortReplay();
    }

    /// <summary>
    /// One scan source: a snapshot (one FindObjectsOfTypeAll or GetComponentsInChildren
    /// call) that returns its item count, then one visit per item that stages zero or more
    /// candidates through <see cref="CctvHudScanJob{TCandidate}.Stage"/>.
    /// </summary>
    internal abstract class CctvHudScanPhase<TCandidate>
    {
        internal abstract int Snapshot();
        internal abstract void Visit(CctvHudScanJob<TCandidate> job, int index);
        /// <summary>Called once after the last visit of a completed pass (not on abandon).</summary>
        internal virtual void OnCompleted() { }
        /// <summary>Drops snapshot references; called when the phase ends or is abandoned.</summary>
        internal virtual void Release() { }
    }

    internal enum CctvHudScanJobState
    {
        Idle,
        Running,
        Completed,
    }

    internal enum CctvHudScanStepResult
    {
        NotRunning,
        Running,
        Published,
    }

    internal enum FocusBeginScan
    {
        UseCache,
        RunFullScan,
    }

    /// <summary>
    /// The focus HUD dim-target scan, split across frames. The job runs the same phases a
    /// unit (one snapshot or one visit) at a time until its per-frame budget passes and
    /// stages the candidates in visit order. The replay of the staged list into the sink
    /// is a final stage of the same job, one candidate per unit under the same budget, and
    /// the pass is complete only after the last candidate was replayed. A synchronous scan
    /// is the same loop with no deadline, so the batched and the focus-time results cannot
    /// drift. The job is also the scene-scan completion state: <see cref="ResolveFocusBegin"/>
    /// decides whether focus can use the published cache.
    /// </summary>
    internal sealed class CctvHudScanJob<TCandidate>
    {
        private readonly CctvHudScanPhase<TCandidate>[] _phases;
        private readonly ICctvHudScanClock _clock;
        private readonly ICctvHudScanSink<TCandidate> _sink;
        private readonly List<TCandidate> _staging = new List<TCandidate>(128);
        private readonly long[] _phaseTicks;
        private readonly long[] _phaseSnapshotTicks;
        private int _phase;
        private int _item;
        // -1 while the current phase's snapshot has not been taken yet.
        private int _itemCount = -1;
        // The replay stage runs after the last phase; _replaying is true between
        // BeginReplay and CompleteReplay/AbortReplay.
        private bool _replaying;
        private int _replayItem;

        internal CctvHudScanJob(CctvHudScanPhase<TCandidate>[] phases, ICctvHudScanClock clock, ICctvHudScanSink<TCandidate> sink)
        {
            _phases = phases ?? throw new ArgumentNullException(nameof(phases));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _phaseTicks = new long[phases.Length];
            _phaseSnapshotTicks = new long[phases.Length];
        }

        internal CctvHudScanJobState State { get; private set; }
        internal bool IsRunning => State == CctvHudScanJobState.Running;
        internal bool IsCompleted => State == CctvHudScanJobState.Completed;

        /// <summary>Per-scan name-walk memo for <see cref="CctvHudDimPrewarm"/>; cleared when a
        /// pass begins, ends or is abandoned.</summary>
        internal Dictionary<int, bool> NameMatchMemo { get; } = new Dictionary<int, bool>();

        /// <summary>Step calls that did work in the current or last pass.</summary>
        internal int Steps { get; private set; }
        /// <summary>Worst single Step, replay included.</summary>
        internal long MaxStepTicks { get; private set; }
        /// <summary>Snapshot and visit time, replay excluded.</summary>
        internal long WorkTicks { get; private set; }
        /// <summary>Replay time (BeginReplay through CompleteReplay), summed over frames.</summary>
        internal long PublishTicks { get; private set; }
        internal long GetPhaseTicks(int phase) => _phaseTicks[phase];
        /// <summary>The part of <see cref="GetPhaseTicks"/> spent in the phase's snapshot unit.</summary>
        internal long GetPhaseSnapshotTicks(int phase) => _phaseSnapshotTicks[phase];
        internal double TicksToMilliseconds(long ticks) => ticks * 1000.0 / _clock.Frequency;

        /// <summary>Starts a new pass from the first phase, discarding any pass in flight and
        /// clearing a completed state.</summary>
        internal void Begin()
        {
            DiscardPass();
            Array.Clear(_phaseTicks, 0, _phaseTicks.Length);
            Array.Clear(_phaseSnapshotTicks, 0, _phaseSnapshotTicks.Length);
            Steps = 0;
            MaxStepTicks = 0;
            WorkTicks = 0;
            PublishTicks = 0;
            State = CctvHudScanJobState.Running;
        }

        /// <summary>Stages a candidate; only meaningful from a phase visit.</summary>
        internal void Stage(TCandidate candidate)
        {
            _staging.Add(candidate);
        }

        /// <summary>Runs at least one unit, then more until <paramref name="budgetMs"/> has
        /// passed. Returns <see cref="CctvHudScanStepResult.Published"/> on the call that
        /// replays the last candidate and completes the pass.</summary>
        internal CctvHudScanStepResult Step(double budgetMs)
        {
            double budgetTicks = budgetMs * _clock.Frequency / 1000.0;
            return StepTicks(budgetTicks >= long.MaxValue ? long.MaxValue : (long)budgetTicks);
        }

        /// <summary>The synchronous scan: the same loop with no deadline.</summary>
        internal CctvHudScanStepResult RunToCompletion() => StepTicks(long.MaxValue);

        /// <summary>Discards the pass in flight; nothing stays published for it (a replay in
        /// progress is aborted and undone by the sink).</summary>
        internal void Abandon()
        {
            if (State != CctvHudScanJobState.Running)
                return;
            DiscardPass();
            State = CctvHudScanJobState.Idle;
        }

        /// <summary>Forgets a completed pass (the published cache was cleared) and abandons a
        /// running one.</summary>
        internal void Reset()
        {
            DiscardPass();
            State = CctvHudScanJobState.Idle;
        }

        /// <summary>
        /// Focus begin: the published cache is used only when a pass completed. Otherwise
        /// the pass in flight is abandoned (its candidates are never published, a replay in
        /// progress is rolled back) and focus runs the full scan itself, as it did before
        /// the prewarm existed.
        /// </summary>
        internal FocusBeginScan ResolveFocusBegin()
        {
            if (State == CctvHudScanJobState.Completed)
                return FocusBeginScan.UseCache;
            Abandon();
            return FocusBeginScan.RunFullScan;
        }

        private CctvHudScanStepResult StepTicks(long budgetTicks)
        {
            if (State != CctvHudScanJobState.Running)
                return CctvHudScanStepResult.NotRunning;

            long start = _clock.Timestamp;
            long deadline = budgetTicks >= long.MaxValue - start ? long.MaxValue : start + budgetTicks;
            long last = start;
            // A budgeted frame takes at most one snapshot (the unbounded call);
            // the next one waits for the next frame even when this one had budget left.
            bool snapshotTaken = false;
            try
            {
                while (true)
                {
                    long now;
                    if (_phase < _phases.Length)
                    {
                        CctvHudScanPhase<TCandidate> phase = _phases[_phase];
                        bool snapshotUnit = _itemCount < 0;
                        if (snapshotUnit && snapshotTaken && deadline != long.MaxValue)
                        {
                            RecordStep(last - start);
                            return CctvHudScanStepResult.Running;
                        }
                        snapshotTaken |= snapshotUnit;
                        if (snapshotUnit)
                        {
                            _itemCount = Math.Max(0, phase.Snapshot());
                            _item = 0;
                        }
                        else
                        {
                            phase.Visit(this, _item);
                            _item++;
                        }

                        now = _clock.Timestamp;
                        long spent = now - last;
                        _phaseTicks[_phase] += spent;
                        if (snapshotUnit)
                            _phaseSnapshotTicks[_phase] += spent;
                        WorkTicks += spent;
                        last = now;

                        if (_item >= _itemCount)
                        {
                            phase.Release();
                            phase.OnCompleted();
                            _phase++;
                            _itemCount = -1;
                        }
                    }
                    else
                    {
                        if (!_replaying)
                        {
                            _replaying = true;
                            _replayItem = 0;
                            _sink.BeginReplay();
                        }

                        if (_replayItem < _staging.Count)
                        {
                            _sink.Replay(_staging[_replayItem]);
                            _replayItem++;
                        }

                        if (_replayItem >= _staging.Count)
                        {
                            _sink.CompleteReplay();
                            _replaying = false;
                            now = _clock.Timestamp;
                            PublishTicks += now - last;
                            last = now;
                            break;
                        }

                        now = _clock.Timestamp;
                        PublishTicks += now - last;
                        last = now;
                    }

                    if (now >= deadline)
                    {
                        RecordStep(last - start);
                        return CctvHudScanStepResult.Running;
                    }
                }

                RecordStep(last - start);
            }
            catch
            {
                // A throwing phase or sink abandons the pass: no cursor is left on the
                // faulting item, a replay in progress is undone, and the job never reports a
                // completed scan.
                Abandon();
                throw;
            }

            _staging.Clear();
            NameMatchMemo.Clear();
            State = CctvHudScanJobState.Completed;
            return CctvHudScanStepResult.Published;
        }

        private void RecordStep(long ticks)
        {
            Steps++;
            if (ticks > MaxStepTicks)
                MaxStepTicks = ticks;
        }

        private void DiscardPass()
        {
            // Every phase, not just the current one: a snapshot taken by an earlier phase can
            // outlive it (the shared Canvas snapshot), and Release is idempotent.
            if (State == CctvHudScanJobState.Running)
            {
                for (int i = 0; i < _phases.Length; i++)
                    _phases[i].Release();
            }
            if (_replaying)
            {
                _replaying = false;
                _sink.AbortReplay();
            }
            _staging.Clear();
            NameMatchMemo.Clear();
            _phase = 0;
            _item = 0;
            _itemCount = -1;
            _replayItem = 0;
        }
    }
}
