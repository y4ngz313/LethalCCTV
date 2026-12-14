using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>What one peer does with a relayed PA start or stop.</summary>
    internal enum CctvPaTransition : byte
    {
        None = 0,
        Start = 1,
        Stop = 2,
        /// <summary>Stop the live operator, then start the new one.</summary>
        Replace = 3,
    }

    /// <summary>What the talker hears of his own PA: a start or a stop chirp, never his voice.</summary>
    internal enum CctvPaChirp : byte
    {
        None = 0,
        Start = 1,
        Stop = 2,
    }

    /// <summary>#1741 X4: the peer side of the PA owner rule (Unity-free, linked into the rows).</summary>
    internal static class CctvPaOwnership
    {
        /// <summary>A stop changes only the live operator; a repeated start changes nothing. The
        /// server relays only accepted frames, so <see cref="CctvPaTransition.Replace"/> is defensive.</summary>
        internal static CctvPaTransition Transition(int currentOperator, int playerId, bool speaking)
        {
            if (!speaking)
                return currentOperator >= 0 && playerId == currentOperator ? CctvPaTransition.Stop : CctvPaTransition.None;
            if (playerId < 0 || playerId == currentOperator)
                return CctvPaTransition.None;
            return currentOperator >= 0 ? CctvPaTransition.Replace : CctvPaTransition.Start;
        }

        /// <summary>The talker's own 2D chirp: only for a relayed PA frame that changed the live
        /// operator and names the local player. Listeners hear the camera speakers instead, and a
        /// repeated or refused frame plays nothing.</summary>
        internal static CctvPaChirp TalkerChirp(bool changed, bool forLocalPlayer, bool speaking)
        {
            if (!changed || !forLocalPlayer)
                return CctvPaChirp.None;
            return speaking ? CctvPaChirp.Start : CctvPaChirp.Stop;
        }
    }

    /// <summary>
    /// #1741 X4: the server's single PA owner (player, start frame, NGO sender). First start wins: a
    /// start is accepted only while nobody owns the PA or from the owner, a stop only from the owner.
    /// Only accepted frames are relayed and every peer, the operator included, applies only relayed
    /// frames, so all peers settle on the server's order. Unity-free so the rows judge it.
    /// </summary>
    internal sealed class CctvPaOwnership<TFrame> where TFrame : class
    {
        private int _ownerPlayerId = -1;
        private ulong _ownerSender;
        private TFrame _startFrame;

        internal bool HasOwner => _ownerPlayerId >= 0;

        internal int OwnerPlayerId => _ownerPlayerId;

        internal TFrame StartFrame => _startFrame;

        /// <summary>Server: true when the frame is accepted and must be relayed; false drops it.</summary>
        internal bool Accept(int playerId, bool speaking, TFrame frame, ulong sender)
        {
            if (playerId < 0)
                return false;
            bool fromOwner = _ownerPlayerId == playerId && _ownerSender == sender;
            if (speaking)
            {
                if (HasOwner && !fromOwner)
                    return false;
                _ownerPlayerId = playerId;
                _ownerSender = sender;
                _startFrame = frame;
                return true;
            }

            if (!fromOwner)
                return false;
            Clear();
            return true;
        }

        /// <summary>Server: the owner's connection left. True with the player whose stop must be broadcast.</summary>
        internal bool ReleaseSender(ulong sender, out int playerId)
        {
            playerId = -1;
            if (!HasOwner || _ownerSender != sender)
                return false;
            playerId = _ownerPlayerId;
            Clear();
            return true;
        }

        /// <summary>Server round reset. True with the player whose stop must be broadcast.</summary>
        internal bool Release(out int playerId)
        {
            playerId = _ownerPlayerId;
            if (!HasOwner)
                return false;
            Clear();
            return true;
        }

        internal void Clear()
        {
            _ownerPlayerId = -1;
            _ownerSender = 0;
            _startFrame = null;
        }
    }

    /// <summary>
    /// #1741 X4: the server's live CCTV voice transmissions, which a late joiner is sent and a leaving
    /// sender ends: every walkie transmission keyed by player, and apart from them the one PA owner.
    /// </summary>
    internal sealed class CctvVoiceServerTable<TFrame> where TFrame : class
    {
        private readonly Dictionary<int, WalkieEntry> _walkie = new Dictionary<int, WalkieEntry>();

        internal readonly CctvPaOwnership<TFrame> PublicAddress = new CctvPaOwnership<TFrame>();

        private struct WalkieEntry
        {
            internal TFrame Start;
            internal ulong Sender;
        }

        internal bool IsEmpty => _walkie.Count == 0 && !PublicAddress.HasOwner;

        internal void TrackWalkie(int playerId, bool speaking, TFrame frame, ulong sender)
        {
            if (speaking)
                _walkie[playerId] = new WalkieEntry { Start = frame, Sender = sender };
            else
                _walkie.Remove(playerId);
        }

        /// <summary>Late join: every live walkie start, then the current PA owner's start (or none).</summary>
        internal void CollectReplay(List<TFrame> replay)
        {
            foreach (KeyValuePair<int, WalkieEntry> pair in _walkie)
                replay.Add(pair.Value.Start);
            if (PublicAddress.HasOwner)
                replay.Add(PublicAddress.StartFrame);
        }

        /// <summary>The sender left: appends its walkie players to <paramref name="walkieEnded"/> and
        /// drops them; true with <paramref name="paPlayer"/> when it owned the PA.</summary>
        internal bool ReleaseSender(ulong sender, List<int> walkieEnded, out int paPlayer)
        {
            int first = walkieEnded.Count;
            foreach (KeyValuePair<int, WalkieEntry> pair in _walkie)
            {
                if (pair.Value.Sender == sender)
                    walkieEnded.Add(pair.Key);
            }
            for (int i = first; i < walkieEnded.Count; i++)
                _walkie.Remove(walkieEnded[i]);
            return PublicAddress.ReleaseSender(sender, out paPlayer);
        }

        internal void Clear()
        {
            _walkie.Clear();
            PublicAddress.Clear();
        }
    }
}
