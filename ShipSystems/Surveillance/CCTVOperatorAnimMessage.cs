using Unity.Netcode;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    public sealed class CCTVOperatorAnimMessage
    {
        public byte Kind;
        public int PlayerId;
        public sbyte JoyX;
        public sbyte JoyY;
        public byte Arg;
        public int Yaw;
        public ulong TargetNetworkId;

        internal static void Write(FastBufferWriter writer, CCTVOperatorAnimMessage message)
        {
            writer.WriteValueSafe(message.Kind);
            writer.WriteValueSafe(message.PlayerId);
            writer.WriteValueSafe(message.JoyX);
            writer.WriteValueSafe(message.JoyY);
            writer.WriteValueSafe(message.Arg);
            writer.WriteValueSafe(message.Yaw);
            writer.WriteValueSafe(message.TargetNetworkId);
        }

        internal static CCTVOperatorAnimMessage Read(FastBufferReader reader)
        {
            var message = new CCTVOperatorAnimMessage();
            reader.ReadValueSafe(out message.Kind);
            reader.ReadValueSafe(out message.PlayerId);
            reader.ReadValueSafe(out message.JoyX);
            reader.ReadValueSafe(out message.JoyY);
            reader.ReadValueSafe(out message.Arg);
            reader.ReadValueSafe(out message.Yaw);
            if (reader.TryBeginRead(8))
                reader.ReadValueSafe(out message.TargetNetworkId);
            return message;
        }
    }
}
