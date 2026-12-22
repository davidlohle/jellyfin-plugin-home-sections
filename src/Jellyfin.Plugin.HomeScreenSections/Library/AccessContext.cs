namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>
    /// homelab: the access (<see cref="ViewerAccess"/>) of the viewer a page is being built for, read before the building
    /// began. What a section computes then is kept under this one: read later, it could be newer than the viewer the
    /// section works with. It flows to the tasks the build starts (an <see cref="AsyncLocal{T}"/>).
    /// </summary>
    internal static class AccessContext
    {
        private static readonly AsyncLocal<string?> s_access = new AsyncLocal<string?>();

        /// <summary>The viewer's access; null when no page is being built.</summary>
        public static string? Access => s_access.Value;

        /// <summary>Builds for this access until the returned scope ends.</summary>
        public static IDisposable Enter(string? access)
        {
            string? previous = s_access.Value;
            s_access.Value = access;
            return new Scope(previous);
        }

        private sealed class Scope : IDisposable
        {
            private readonly string? m_previous;

            public Scope(string? previous) => m_previous = previous;

            public void Dispose() => s_access.Value = m_previous;
        }
    }
}
