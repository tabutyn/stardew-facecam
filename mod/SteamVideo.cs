using Steamworks;
using System.Runtime.InteropServices;

namespace FarmerFaceCam;

// Stardew ships the v002 exports and message structures, but its particular
// Steamworks.NET build has no public managed NetworkingMessages wrapper.
// Use the already initialized Steam client. Never pump or close game sockets.
internal sealed class SteamVideo
{
    private const int Channel = 0x4643;
    internal const string Api = "steam_api64";
    private readonly IntPtr messages;
    private readonly IntPtr[] buffers = new IntPtr[32];
    internal readonly ulong Local;

    [DllImport(Api)] private static extern IntPtr SteamAPI_SteamNetworkingMessages_SteamAPI_v002();
    [DllImport(Api)] private static extern EResult SteamAPI_ISteamNetworkingMessages_SendMessageToUser(
        IntPtr self, ref SteamNetworkingIdentity peer, byte[] data, uint size, int flags, int channel);
    [DllImport(Api)] private static extern int SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(
        IntPtr self, int channel, [Out] IntPtr[] results, int limit);
    [DllImport(Api)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingMessages_CloseChannelWithUser(
        IntPtr self, ref SteamNetworkingIdentity peer, int channel);

    internal SteamVideo()
    {
        var user = SteamUser.GetSteamID();
        if (!user.IsValid() || !SteamUser.BLoggedOn()) throw new InvalidOperationException("Steam offline");
        Local = user.m_SteamID;
        messages = SteamAPI_SteamNetworkingMessages_SteamAPI_v002();
        if (messages == IntPtr.Zero) throw new InvalidOperationException("Steam messages unavailable");
    }

    internal bool Send(ulong id, byte[] data, bool hello = false)
    {
        SteamNetworkingIdentity identity = default;
        identity.SetSteamID64(id);
        // A bidirectional greeting implicitly accepts only known, eligible peers.
        // Send media without queuing it while a route is unavailable.
        int flags = hello ? Constants.k_nSteamNetworkingSend_UnreliableNoNagle
                          : Constants.k_nSteamNetworkingSend_UnreliableNoDelay;
        return SteamAPI_ISteamNetworkingMessages_SendMessageToUser(messages, ref identity, data,
            (uint)data.Length, flags | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession, Channel) == EResult.k_EResultOK;
    }

    internal void Poll(Action<ulong, byte[]> receive)
    {
        int count = SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(messages, Channel, buffers, buffers.Length);
        try
        {
            long now = (long)SteamNetworkingUtils.GetLocalTimestamp();
            for (int i = 0; i < count; i++)
            {
                var message = SteamNetworkingMessage_t.FromIntPtr(buffers[i]);
                if (message.m_cbSize < Wire.Header + 6 || message.m_cbSize > Wire.Header + Native.MaxPacket ||
                    now - (long)message.m_usecTimeReceived > Wire.ExpiryMs * 1000L ||
                    message.m_pData == IntPtr.Zero) continue;
                var data = new byte[message.m_cbSize];
                Marshal.Copy(message.m_pData, data, 0, data.Length);
                receive(message.m_identityPeer.GetSteamID64(), data);
            }
        }
        finally
        {
            for (int i = 0; i < count; ++i) SteamNetworkingMessage_t.Release(buffers[i]);
        }
    }

    internal void Close(ulong id)
    {
        SteamNetworkingIdentity identity = default;
        identity.SetSteamID64(id);
        SteamAPI_ISteamNetworkingMessages_CloseChannelWithUser(messages, ref identity, Channel);
    }
}
