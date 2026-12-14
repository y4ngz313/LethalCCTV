using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Facility.Cameras
{
    // The accepted mount, never the live transform after a sweep or operator movement.
    internal struct SupportCameraPose
    {
        internal int Index, Tile, Corner, Mount;
        internal Vector3 Position, CornerLocal, Normal;
        internal Quaternion Rotation;
        internal float Height, Fov;
        internal bool Retarget;

        internal bool Valid
        {
            get
            {
                float norm = Rotation.x * Rotation.x + Rotation.y * Rotation.y +
                             Rotation.z * Rotation.z + Rotation.w * Rotation.w;
                return Index >= 0 && Tile >= 0 && Mount >= 0 && Mount <= 1 &&
                       Position.sqrMagnitude < 1e10f && CornerLocal.sqrMagnitude < 1e10f &&
                       Normal.sqrMagnitude <= 1.01f && Height >= 0 && Height < 10000 &&
                       norm >= 0.999f && norm <= 1.001f && Fov > 0 && Fov < 180;
            }
        }
    }

    internal sealed class SupportCameraSnapshot
    {
        // Each entry has four ints, fifteen floats and a flag. Bound the allocation before reading.
        internal const int Limit = 256;
        private const int EntryBytes = 4 * sizeof(int) + 15 * sizeof(float) + 1;
        internal ulong Ticket;
        internal int BaseCount;
        internal SupportCameraPose[] Poses;

        internal static void Write(FastBufferWriter writer, SupportCameraSnapshot snapshot)
        {
            writer.WriteValueSafe(snapshot.Ticket);
            writer.WriteValueSafe(snapshot.BaseCount);
            writer.WriteValueSafe(snapshot.Poses.Length);
            foreach (SupportCameraPose p in snapshot.Poses)
            {
                writer.WriteValueSafe(p.Index);
                writer.WriteValueSafe(p.Tile);
                writer.WriteValueSafe(p.Corner);
                writer.WriteValueSafe(p.Mount);
                writer.WriteValueSafe(p.Position);
                writer.WriteValueSafe(p.CornerLocal);
                writer.WriteValueSafe(p.Normal);
                writer.WriteValueSafe(p.Rotation);
                writer.WriteValueSafe(p.Height);
                writer.WriteValueSafe(p.Fov);
                writer.WriteValueSafe((byte)(p.Retarget ? 1 : 0));
            }
        }

        internal static SupportCameraSnapshot Read(FastBufferReader reader)
        {
            reader.ReadValueSafe(out ulong ticket);
            reader.ReadValueSafe(out int baseCount);
            reader.ReadValueSafe(out int count);
            if (count < 0 || count > Limit || reader.Length - reader.Position != count * EntryBytes)
                return null;

            var poses = new SupportCameraPose[count];
            var indices = new HashSet<int>();
            int next = baseCount;
            for (int i = 0; i < count; i++)
            {
                ref SupportCameraPose p = ref poses[i];
                reader.ReadValueSafe(out p.Index);
                reader.ReadValueSafe(out p.Tile);
                reader.ReadValueSafe(out p.Corner);
                reader.ReadValueSafe(out p.Mount);
                reader.ReadValueSafe(out p.Position);
                reader.ReadValueSafe(out p.CornerLocal);
                reader.ReadValueSafe(out p.Normal);
                reader.ReadValueSafe(out p.Rotation);
                reader.ReadValueSafe(out p.Height);
                reader.ReadValueSafe(out p.Fov);
                reader.ReadValueSafe(out byte flag);
                p.Retarget = flag == 1;
                if (flag > 1 || !p.Valid || !indices.Add(p.Index) ||
                    (p.Retarget ? p.Index >= baseCount : p.Index != next++))
                    return null;
            }
            return new SupportCameraSnapshot { Ticket = ticket, BaseCount = baseCount, Poses = poses };
        }
    }

    // One immutable answer per dungeon pass. The client supplies the generation so a late
    // joiner need not have seen the same number of rounds as the host.
    internal sealed class SupportCameraReplay
    {
        private uint _generation;
        internal ulong Ticket { get; private set; }
        internal bool Waiting { get; private set; }
        internal SupportCameraSnapshot Pending { get; private set; }

        internal void Begin(int seed)
        {
            Pending = null;
            Ticket = ((ulong)++_generation << 32) | (uint)seed;
            Waiting = true;
        }

        internal void Reset()
        {
            Waiting = false;
            Pending = null;
        }

        internal SupportCameraSnapshot TakeReady(bool assigned, Predicate<SupportCameraPose> matches)
        {
            if (!assigned || Pending == null) return null;
            SupportCameraSnapshot snapshot = Pending;
            Pending = null;
            foreach (SupportCameraPose pose in snapshot.Poses)
                if (!matches(pose)) return null;
            return snapshot;
        }

        internal bool Accept(SupportCameraSnapshot snapshot, int baseCount, Predicate<SupportCameraPose> matches)
        {
            if (!Waiting || snapshot == null || snapshot.Ticket != Ticket || snapshot.BaseCount != baseCount)
                return false;
            foreach (SupportCameraPose pose in snapshot.Poses)
                if (!matches(pose)) return false;
            Waiting = false;
            Pending = snapshot;
            return true;
        }
    }
}
