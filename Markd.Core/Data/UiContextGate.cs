namespace Markd.Core.Data
{
    /// <summary>
    /// Serializes use of the app's long-lived <see cref="MarkdDbContext"/>. The UI services hold it for each call, so
    /// a read and the save that follows cannot be split by a sync refresh clearing the change tracker (that would
    /// detach what was read and silently drop the edit), and the refresh holds it around the clear. Not reentrant: a
    /// service call holding it must not call another gated call.
    /// </summary>
    public sealed class UiContextGate
    {
        private readonly SemaphoreSlim _semaphore = new(1, 1);

        public async Task<IDisposable> EnterAsync()
        {
            await _semaphore.WaitAsync();
            return new Releaser(_semaphore);
        }

        private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    semaphore.Release();
            }
        }
    }
}
