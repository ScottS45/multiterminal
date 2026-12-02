using System;
using System.Collections.Generic;
using System.Linq;

namespace MultiTerminal.Conversation
{
    /// <summary>Tracks only continuous idle episodes observed from native thread status events.</summary>
    internal sealed class HelperIdleTracker
    {
        private readonly Dictionary<string, DateTime> _idleSince = new();
        private readonly HashSet<string> _notified = new();

        public void ObserveIdle(string id, DateTime now)
        {
            if (!_idleSince.ContainsKey(id)) _idleSince.Add(id, now);
        }

        public bool ObserveActivity(string id)
        {
            _idleSince.Remove(id);
            return _notified.Remove(id);
        }

        public TimeSpan? NextDelay(DateTime now, TimeSpan threshold, Func<string, bool> eligible)
        {
            var due = _idleSince.Where(entry => !_notified.Contains(entry.Key) && eligible(entry.Key))
                .Select(entry => entry.Value + threshold).ToList();
            if (due.Count == 0) return null;
            return due.Min() - now;
        }

        public List<string> TakeDue(DateTime now, TimeSpan threshold, Func<string, bool> eligible)
        {
            var due = _idleSince.Where(entry => !_notified.Contains(entry.Key) &&
                entry.Value + threshold <= now && eligible(entry.Key)).Select(entry => entry.Key).ToList();
            foreach (var id in due) _notified.Add(id);
            return due;
        }
    }
}
