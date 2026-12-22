namespace Jellyfin.Plugin.HomeScreenSections.Data
{
    /// <summary>
    /// homelab: a page being laid out, for the requests that need it: one of them builds it, the rest wait for the part
    /// they need, and all of them hear of it when it fails.
    /// </summary>
    internal sealed class PageBuild
    {
        /// <summary>The longest a request waits for a page. The web client then shows Jellyfin's own home.</summary>
        internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

        private readonly Lock m_gate = new Lock();
        private bool m_begun; // guarded by m_gate
        private Exception? m_error; // guarded by m_gate
        private TaskCompletionSource m_step = NewStep(); // guarded by m_gate; completed and replaced at each step

        /// <summary>True for the one caller who is to build the page.</summary>
        public bool TryBegin()
        {
            lock (m_gate)
            {
                bool first = !m_begun;
                m_begun = true;
                return first;
            }
        }

        /// <summary>Part of the page is ready, or all of it: whoever waits looks again.</summary>
        public void Step() => Advance(null);

        /// <summary>The page won't be ready: whoever waits for the rest of it is told why.</summary>
        public void Fail(Exception error) => Advance(error);

        /// <summary>Waits until <paramref name="isReady"/>, asked again at every step.</summary>
        /// <exception cref="InvalidOperationException">The build failed before that.</exception>
        /// <exception cref="TimeoutException">It took longer than <see cref="LongestWait"/>.</exception>
        public async Task WaitUntil(Func<bool> isReady, TimeProvider time, CancellationToken cancellationToken)
        {
            long began = time.GetTimestamp();
            while (true)
            {
                // The next step is taken before looking, so that one that comes in between isn't missed.
                Task step;
                Exception? error;
                lock (m_gate)
                {
                    step = m_step.Task;
                    error = m_error;
                }

                if (isReady())
                {
                    return;
                }

                if (error != null)
                {
                    throw new InvalidOperationException("The page couldn't be built.", error);
                }

                TimeSpan left = LongestWait - time.GetElapsedTime(began);
                if (left <= TimeSpan.Zero)
                {
                    throw new TimeoutException("The page wasn't built in time.");
                }

                await step.WaitAsync(left, time, cancellationToken);
            }
        }

        private static TaskCompletionSource NewStep() => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        private void Advance(Exception? error)
        {
            TaskCompletionSource done;
            lock (m_gate)
            {
                m_error ??= error;
                done = m_step;
                m_step = NewStep();
            }

            done.SetResult();
        }
    }
}
