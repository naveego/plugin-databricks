using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PluginDatabricksTest.TestHelpers
{
    /// <summary>
    /// A clock and Task.Delay replacement: delays return at once and move the clock forward
    /// </summary>
    public class FakeTime
    {
        public DateTime Now { get; set; } = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public List<TimeSpan> Delays { get; } = new List<TimeSpan>();

        /// <summary>
        /// Runs before each delay, e.g. to cancel a token mid-poll
        /// </summary>
        public Action OnDelay { get; set; }

        public DateTime UtcNow()
        {
            return Now;
        }

        public Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            OnDelay?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            Delays.Add(delay);
            Now += delay;
            return Task.CompletedTask;
        }
    }
}
