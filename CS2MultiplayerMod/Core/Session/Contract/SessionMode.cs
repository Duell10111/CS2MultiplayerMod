namespace CS2MultiplayerMod.Core.Session
{
    /// <summary>
    /// What a session shares. Chosen by the host and announced in the handshake; a client follows the host.
    /// Stable on the wire: append, never renumber.
    /// </summary>
    public enum SessionMode : byte
    {
        /// <summary>Everyone plays the host's city: the world is streamed and gameplay is replicated.</summary>
        SharedCity = 0,

        /// <summary>
        /// Every player keeps their own city. No world is streamed and no gameplay is replicated; the
        /// session only carries chat and inter-city trade (see <see cref="Trade.RegionalMarket"/>).
        /// </summary>
        TradeRegion = 1,
    }
}
