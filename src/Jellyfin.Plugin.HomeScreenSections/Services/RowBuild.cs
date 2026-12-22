namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    /// <summary>
    /// homelab: a row being built to be kept (<see cref="SectionResultCache"/>), as the statistics cache its section
    /// reads from sees it (<see cref="PerUserComputedStatsCache"/>). An answer is only as fresh as what it was built
    /// from: here the statistics cache says when it handed out old statistics, and the row cache says when it won't do.
    /// It flows to the work the section starts (an <see cref="AsyncLocal{T}"/>).
    /// </summary>
    internal sealed class RowBuild : IDisposable
    {
        private static readonly AsyncLocal<RowBuild?> s_current = new AsyncLocal<RowBuild?>();

        private volatile bool m_outdated; // set from any thread the section works on, read once it has finished

        private RowBuild(string access, bool needsCurrent)
        {
            Access = access;
            NeedsCurrent = needsCurrent;
        }

        /// <summary>The row being built here, if any.</summary>
        public static RowBuild? Current => s_current.Value;

        /// <summary>The viewer's access; statistics computed for another aren't theirs.</summary>
        public string Access { get; }

        /// <summary>
        /// True for a rebuild nobody is waiting for: out-of-date statistics are computed anew. Someone waiting gets the
        /// old ones, as before, and the row is rebuilt behind them.
        /// </summary>
        public bool NeedsCurrent { get; }

        /// <summary>The section was given old statistics, or none because computing them failed.</summary>
        public bool Outdated => m_outdated;

        public static RowBuild Begin(string access, bool needsCurrent)
        {
            RowBuild row = new RowBuild(access, needsCurrent);
            s_current.Value = row;
            return row;
        }

        public void MarkOutdated() => m_outdated = true;

        public void Dispose() => s_current.Value = null;
    }
}
