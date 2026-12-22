namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    /// <summary>
    /// homelab: when a burst of library changes has settled: after <c>quiet</c> without a change, or after
    /// <c>maxWait</c> since the burst's first change if it never goes quiet.
    /// </summary>
    internal sealed class LibraryChanges
    {
        private readonly TimeProvider m_time;
        private readonly TimeSpan m_quiet;
        private readonly TimeSpan m_maxWait;
        private readonly Lock m_gate = new Lock();
        private (long First, long Last)? m_burst; // guarded by m_gate; timestamps of m_time

        public LibraryChanges(TimeProvider time, TimeSpan quiet, TimeSpan maxWait)
        {
            m_time = time;
            m_quiet = quiet;
            m_maxWait = maxWait;
        }

        /// <summary>One change. Jellyfin raises these thousands of times in a scan, inside its own loop.</summary>
        public void Changed()
        {
            long now = m_time.GetTimestamp();
            lock (m_gate)
            {
                m_burst = (m_burst?.First ?? now, now);
            }
        }

        /// <summary>True once per settled burst; the next change starts a new one.</summary>
        public bool TakeSettled()
        {
            lock (m_gate)
            {
                if (m_burst is not { } burst
                    || (m_time.GetElapsedTime(burst.Last) < m_quiet && m_time.GetElapsedTime(burst.First) < m_maxWait))
                {
                    return false;
                }

                m_burst = null;
                return true;
            }
        }
    }
}
