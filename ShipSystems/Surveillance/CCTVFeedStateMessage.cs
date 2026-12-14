using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    public sealed class CCTVFeedStateMessage
    {
        public const int UnsetTargetId = int.MinValue;

        public byte Kind;
        public int PlayerId;
        public byte FeedMode;
        public int OperatorId;
        public int ActiveSlot = -1;
        public byte FeedKind = (byte)SurveillanceFeedKind.Facility;
        public int FeedTargetId = UnsetTargetId;
        public short YawQuantized;
        public short PitchQuantized;
        public ushort ZoomFovQuantized;

        public static short QuantizeAngle(float degrees)
        {
            return (short)Mathf.RoundToInt(Mathf.Clamp(degrees, -180f, 180f) * 100f);
        }

        public static float DequantizeAngle(short quantized)
        {
            return quantized * 0.01f;
        }

        public static ushort QuantizeFov(float fovDegrees)
        {
            if (fovDegrees <= 0.01f || float.IsNaN(fovDegrees) || float.IsInfinity(fovDegrees))
                return 0;
            return (ushort)Mathf.RoundToInt(Mathf.Clamp(fovDegrees, 5f, 179f) * 100f);
        }

        public static float DequantizeFov(ushort quantized)
        {
            return quantized == 0 ? 0f : quantized * 0.01f;
        }

        internal static void Write(FastBufferWriter writer, CCTVFeedStateMessage message)
        {
            writer.WriteValueSafe(message.Kind);
            writer.WriteValueSafe(message.PlayerId);
            writer.WriteValueSafe(message.FeedMode);
            writer.WriteValueSafe(message.OperatorId);
            writer.WriteValueSafe(message.ActiveSlot);
            writer.WriteValueSafe(message.FeedKind);
            writer.WriteValueSafe(message.FeedTargetId);
            writer.WriteValueSafe(message.YawQuantized);
            writer.WriteValueSafe(message.PitchQuantized);
            writer.WriteValueSafe(message.ZoomFovQuantized);
        }

        internal static CCTVFeedStateMessage Read(FastBufferReader reader)
        {
            var message = new CCTVFeedStateMessage();
            reader.ReadValueSafe(out message.Kind);
            reader.ReadValueSafe(out message.PlayerId);
            reader.ReadValueSafe(out message.FeedMode);
            reader.ReadValueSafe(out message.OperatorId);
            reader.ReadValueSafe(out message.ActiveSlot);
            if (reader.TryBeginRead(11))
            {
                reader.ReadValueSafe(out message.FeedKind);
                reader.ReadValueSafe(out message.FeedTargetId);
                reader.ReadValueSafe(out message.YawQuantized);
                reader.ReadValueSafe(out message.PitchQuantized);
                reader.ReadValueSafe(out message.ZoomFovQuantized);
            }
            return message;
        }
    }
}
