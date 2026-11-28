using System;
using System.Collections.Generic;
using BepInEx.Logging;
using Unity.Collections;
using Unity.Netcode;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Lifecycle;
using Y4NGZCore.Modules.Net;

namespace Y4NGZCompany.Core
{
    /// <summary>
    /// The string codec and the registration pump shared by every <see cref="CctvMessageChannel{T}"/>.
    ///
    /// <para><b>Why a pump.</b> A client has to have a channel's handler registered before the
    /// host's first frame for it arrives, and a client that never sends on that channel would
    /// otherwise never register at all. Every live channel is therefore ensured each frame from
    /// <see cref="ModuleTickRegistry"/>, which every Y4NGZ host pumps from frame 0, in the slot the
    /// Core module handshake keeps its own named messages bound from: binding a handler exchanges
    /// no feature state, and it has to land before anything this frame sends.
    /// <see cref="NamedMessageRegistration"/> moves the handler to each new
    /// <c>CustomMessagingManager</c>, so host/leave/host-again cycles re-register on their own.</para>
    /// </summary>
    internal static class CctvMessageChannel
    {
        private static readonly List<NamedMessageRegistration> LiveRegistrations = new List<NamedMessageRegistration>();
        private static bool _pumpArmed;

        internal static void Track(NamedMessageRegistration registration)
        {
            LiveRegistrations.Add(registration);
            if (!_pumpArmed)
            {
                _pumpArmed = ModuleTickRegistry.RegisterTick(
                    SurveillancePluginInfo.PLUGIN_GUID,
                    ModuleTickOrder.ModuleHandshake,
                    nameof(CctvMessageChannel),
                    EnsureAllRegistered);
            }
        }

        internal static void Untrack(NamedMessageRegistration registration)
        {
            // ModuleTickRegistry has no per-tick removal; the shared pump stays armed and an empty list makes it a no-op.
            LiveRegistrations.Remove(registration);
        }

        private static void EnsureAllRegistered()
        {
            for (int i = 0; i < LiveRegistrations.Count; i++)
                LiveRegistrations[i].EnsureRegistered();
        }

        /// <summary>A presence flag, then the string, so a null field arrives as null.</summary>
        internal static void WriteString(FastBufferWriter writer, string value)
        {
            bool present = value != null;
            writer.WriteValueSafe(present);
            if (present)
                writer.WriteValueSafe(value);
        }

        internal static string ReadString(FastBufferReader reader)
        {
            reader.ReadValueSafe(out bool present);
            if (!present)
                return null;

            reader.ReadValueSafe(out string value);
            return value;
        }
    }

    /// <summary>
    /// One NGO named message carrying <typeparamref name="T"/>, with the behaviour of the LNAPI
    /// 3.4.2 message type the CCTV channels were written against.
    ///
    /// <para><b>Wire.</b> The message name is the channel name; the first byte of every frame is
    /// its direction. A to-server frame is handled only on the server, with NGO's sender id. A
    /// to-clients frame is accepted only from <see cref="NetworkManager.ServerClientId"/> and is
    /// ignored on the host, which handled its own copy inside <see cref="SendClients"/>. Delivery is
    /// LNAPI's <see cref="NetworkDelivery.ReliableFragmentedSequenced"/>, so a payload with strings
    /// may outgrow one MTU. Nothing is replayed to a late joiner, exactly as with LNAPI.</para>
    ///
    /// <para><b>Host loopback.</b> As in LNAPI, the host never sends to itself.
    /// <see cref="SendServer"/> runs the server handler synchronously with the host's client id;
    /// <see cref="SendClients"/> runs the host's client handler synchronously first, then sends one
    /// frame to every other connected client. Callers rely on that order: a device request records
    /// its pending id before sending because the host's result arrives inside the call. Unlike
    /// LNAPI, the host's copy is decoded from the same bytes a remote peer receives, so a solo host
    /// exercises every payload's wire format.</para>
    ///
    /// <para><b>Not connected.</b> Both sends throw, as LNAPI's do; the feed sync relies on that to
    /// fail open into local state. A handler exception is caught and logged per frame.</para>
    /// </summary>
    internal sealed class CctvMessageChannel<T>
    {
        private const byte ToServer = 1;
        private const byte ToClients = 2;
        private const NetworkDelivery Delivery = NetworkDelivery.ReliableFragmentedSequenced;
        private const int InitialFrameBytes = 256;
        // LNAPI warns above this size; every CCTV payload is a few hundred bytes at most.
        private const int MaxFrameBytes = 64 * 1024;

        private readonly string _name;
        private readonly Action<FastBufferWriter, T> _write;
        private readonly Func<FastBufferReader, T> _read;
        private readonly Action<T, ulong> _onServerReceived;
        private readonly Action<T> _onClientReceived;
        private readonly NamedMessageRegistration _registration;
        private readonly List<ulong> _remoteClients = new List<ulong>();
        private bool _shutdown;
        private bool _loggedToServer;
        private bool _loggedToClients;

        internal CctvMessageChannel(
            string name,
            Action<FastBufferWriter, T> write,
            Func<FastBufferReader, T> read,
            Action<T, ulong> onServerReceived,
            Action<T> onClientReceived)
        {
            _name = name;
            _write = write;
            _read = read;
            _onServerReceived = onServerReceived;
            _onClientReceived = onClientReceived;
            _registration = new NamedMessageRegistration(
                "LethalCCTV " + name,
                new NamedMessageHandler(name, OnNamedMessage));
            _registration.Registered += OnRegistered;
            CctvMessageChannel.Track(_registration);
            _registration.EnsureRegistered();
        }

        internal void SendServer(T payload)
        {
            NetworkManager network = RequireSession();
            using (FastBufferWriter writer = WriteFrame(ToServer, payload))
            {
                if (network.IsServer)
                {
                    DeliverLocal(network.LocalClientId, writer);
                    return;
                }

                network.CustomMessagingManager.SendNamedMessage(_name, NetworkManager.ServerClientId, writer, Delivery);
            }
        }

        internal void SendClients(T payload)
        {
            NetworkManager network = RequireSession();
            if (!network.IsServer)
                throw new InvalidOperationException($"CCTV net {_name}: only the host sends to clients.");

            using (FastBufferWriter writer = WriteFrame(ToClients, payload))
            {
                ulong localClientId = network.LocalClientId;
                if (network.IsHost)
                    DeliverLocal(localClientId, writer);

                // Filled after the local handler: a handler that sends on this channel again
                // finishes with the list before this call touches it.
                _remoteClients.Clear();
                IReadOnlyList<ulong> connected = network.ConnectedClientsIds;
                for (int i = 0; i < connected.Count; i++)
                {
                    if (connected[i] != localClientId)
                        _remoteClients.Add(connected[i]);
                }

                if (_remoteClients.Count > 0)
                    network.CustomMessagingManager.SendNamedMessage(_name, _remoteClients, writer, Delivery);
            }
        }

        /// <summary>One to-clients frame to a single remote client (a late joiner's replay). The host
        /// never sends to itself, so its own id is a no-op.</summary>
        internal void SendClient(ulong clientId, T payload)
        {
            NetworkManager network = RequireSession();
            if (!network.IsServer)
                throw new InvalidOperationException($"CCTV net {_name}: only the host sends to clients.");
            if (clientId == network.LocalClientId)
                return;

            using (FastBufferWriter writer = WriteFrame(ToClients, payload))
                network.CustomMessagingManager.SendNamedMessage(_name, clientId, writer, Delivery);
        }

        /// <summary>Unregisters the handler for good; replaces LNAPI's <c>ClearSubscriptions</c>.</summary>
        internal void Shutdown()
        {
            if (_shutdown)
                return;

            _shutdown = true;
            CctvMessageChannel.Untrack(_registration);
            _registration.Detach();
        }

        private NetworkManager RequireSession()
        {
            if (_shutdown)
                throw new InvalidOperationException($"CCTV net {_name}: channel is shut down.");

            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsConnectedClient)
                throw new InvalidOperationException($"CCTV net {_name}: not connected to a server.");

            _registration.EnsureRegistered();
            if (!_registration.IsRegistered)
                throw new InvalidOperationException($"CCTV net {_name}: not registered on the live session.");

            return network;
        }

        private FastBufferWriter WriteFrame(byte direction, T payload)
        {
            var writer = new FastBufferWriter(InitialFrameBytes, Allocator.Temp, MaxFrameBytes);
            try
            {
                writer.WriteValueSafe(direction);
                _write(writer, payload);
                return writer;
            }
            catch
            {
                writer.Dispose();
                throw;
            }
        }

        private void DeliverLocal(ulong sender, FastBufferWriter writer)
        {
            using (var reader = new FastBufferReader(writer, Allocator.None))
                Receive(sender, reader, local: true);
        }

        private void OnNamedMessage(ulong sender, FastBufferReader reader)
        {
            Receive(sender, reader, local: false);
        }

        private void Receive(ulong sender, FastBufferReader reader, bool local)
        {
            byte direction = 0;
            try
            {
                NetworkManager network = NetworkManager.Singleton;
                if (network == null)
                    return;

                reader.ReadValueSafe(out direction);
                if (direction == ToServer)
                {
                    if (!network.IsServer)
                        return;
                    _onServerReceived?.Invoke(_read(reader), sender);
                }
                else if (direction == ToClients)
                {
                    if (!local && (sender != NetworkManager.ServerClientId || network.IsServer))
                        return;
                    _onClientReceived?.Invoke(_read(reader));
                }
                else
                {
                    return;
                }

                LogFrame(direction, sender, reader.Length, local);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CCTV net {_name}: {DirectionName(direction)} frame from client {sender} failed " +
                    $"(local={local}): {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void LogFrame(byte direction, ulong sender, int bytes, bool local)
        {
            ManualLogSource log = SurveillanceBootstrap.Log;
            if (log == null)
                return;

            string frame = $"{DirectionName(direction)} frame handled (sender {sender}, {bytes} bytes, local={local})";
            bool first = direction == ToServer ? !_loggedToServer : !_loggedToClients;
            if (first)
            {
                if (direction == ToServer)
                    _loggedToServer = true;
                else
                    _loggedToClients = true;
                log.LogInfo($"[LethalCCTV] CCTV net {_name}: first {frame}");
            }

            log.LogDebug($"[LethalCCTV] CCTV net {_name}: {frame}");
        }

        private void OnRegistered(NetworkManager network)
        {
            // A fresh CustomMessagingManager is a new session: report its first frames again.
            _loggedToServer = false;
            _loggedToClients = false;
        }

        private static string DirectionName(byte direction)
        {
            return direction == ToServer ? "to-server" : direction == ToClients ? "to-clients" : "unknown";
        }
    }
}
