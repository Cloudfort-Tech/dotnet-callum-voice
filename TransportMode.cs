namespace Callum.Voice
{
    /// <summary>
    /// Which carrier the protocol-v2 audio data plane is allowed to use — the one
    /// switch that decides UDP versus WebSocket/TCP. Every SDK exposes the same
    /// three values through the same doors: a config assignment
    /// (<see cref="VoiceConfig.TransportMode"/>), the <c>CallumClient</c>
    /// constructor argument plus <c>SetTransportMode</c>, and the Unity Inspector
    /// dropdown on <c>CallemBehaviour</c>.
    ///
    /// The mode never changes what is on the wire: the <c>0xCF</c> v2 framing is
    /// byte-identical on both carriers, which is exactly what lets a UDP peer and a
    /// WebSocket peer talk in the same room. Only the socket carrying it changes.
    /// </summary>
    public enum TransportMode
    {
        /// <summary>
        /// Today's behaviour. The UDP data plane is bound as soon as the relay offers
        /// a <c>udp_token</c>, and when the token never arrives or its handshake does
        /// not complete, audio falls back to the WebSocket data plane silently — the
        /// call keeps working on any network and <c>Transport</c> says which plane won.
        /// </summary>
        Auto = 0,

        /// <summary>
        /// Never open a UDP socket, even when the relay issues a token: the token is
        /// remembered for the relay's renewals and deliberately never turned into a
        /// socket. Audio, spatial updates and RTT probes all travel over the WebSocket
        /// control connection, keeping the byte-identical v2 framing. The tradeoff is
        /// TCP head-of-line blocking; the gain is one port, one metered path, and a
        /// transport that survives proxying and hostile networks.
        /// </summary>
        WebSocket = 1,

        /// <summary>
        /// The UDP data plane is required. Audio frames are <b>not</b> carried over the
        /// WebSocket control connection, so while UDP is not established nothing is
        /// transmitted: the refused frames are counted (<c>FramesRefused</c>) so a caller
        /// can see why the room hears nothing, and the existing degraded event fires with
        /// a reason naming the mode instead of the change being silent. A misconfigured
        /// deployment fails loudly rather than quietly becoming a TCP call.
        /// </summary>
        Udp = 2,
    }
}
