using System;
using System.Globalization;
using Kaisentlaia.KsCartographyTableMod.API.Server;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace Kaisentlaia.KsCartographyTableMod.API.Common
{
    /// <summary>
    /// Does all the work on the map databases of one side, one job at a time and in order,
    /// so that the main thread never waits for them. The storage belongs to the worker
    /// thread; the results are handled on the main thread.
    /// </summary>
    internal sealed class BackgroundMapWorker<TStorage> : IDisposable where TStorage : class, IDisposable
    {
        private readonly ILogger logger;
        private readonly int stopTimeoutMs;
        private readonly SerialDatabaseWorker<TStorage> worker;
        private volatile bool isStopping;

        /// <summary> True until the results of all the queued work were handled. </summary>
        internal bool HasPendingWork => worker.OutstandingJobs > 0;

        internal BackgroundMapWorker(ILogger logger, System.Func<TStorage> createStorage, Action<Action> runOnMainThread, int stopTimeoutMs)
        {
            this.logger = logger;
            this.stopTimeoutMs = stopTimeoutMs;
            // The waypoint positions are saved as text, so both threads must format numbers
            // in the same way.
            CultureInfo culture = CultureInfo.CurrentCulture;
            worker = new SerialDatabaseWorker<TStorage>(
                () =>
                {
                    CultureInfo.CurrentCulture = culture;
                    return createStorage();
                },
                callback =>
                {
                    if (!isStopping)
                    {
                        runOnMainThread(callback);
                    }
                },
                // Acks already limit how much the players can queue, and work that keeps
                // the maps consistent must never be refused.
                maximumJobs: int.MaxValue,
                maximumBytes: long.MaxValue);
        }

        /// <summary>
        /// Queues work on the map databases. onDone and onError run on the main thread.
        /// </summary>
        internal void Run<TResult>(BlockPos position, System.Func<TStorage, TResult> work, Action<TResult> onDone, Action onError = null)
        {
            void Handle(Action handler)
            {
                try
                {
                    handler?.Invoke();
                }
                catch (Exception ex)
                {
                    logger.Error($"{CartographyTableConstants.MAP_EVENT} Failed to handle the result of map work for the table at {position}: {ex}");
                }
            }

            worker.TryEnqueue(
                work,
                result => Handle(() => onDone?.Invoke(result)),
                error =>
                {
                    logger.Error($"{CartographyTableConstants.MAP_EVENT} Map work failed for the table at {position}: {error}");
                    Handle(onError);
                });
        }

        /// <summary>
        /// Waits for the queued work to be saved. Its results are not handled anymore.
        /// </summary>
        public void Dispose()
        {
            isStopping = true;
            worker.Complete();
            try
            {
                if (!worker.Completion.Wait(stopTimeoutMs))
                {
                    logger.Error($"{CartographyTableConstants.MAP_EVENT} Some map data could not be saved in time before stopping.");
                }
            }
            catch (AggregateException ex)
            {
                logger.Error($"{CartographyTableConstants.MAP_EVENT} Error while closing the map databases: {ex}");
            }
            worker.Dispose();
        }
    }
}
