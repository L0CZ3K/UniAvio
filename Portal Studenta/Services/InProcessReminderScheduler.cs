using System.Diagnostics;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Lekki harmonogram wewnątrzprocesowy oparty na pojedynczym <see cref="System.Threading.Timer"/>.
    /// Używany na Windowsie w trybie unpackaged (<c>WindowsPackageType=None</c>) do wyzwalania
    /// zaplanowanych przypomnień o zajęciach w tle działania procesu (także po zminimalizowaniu okna).
    /// </summary>
    public sealed class InProcessReminderScheduler : IDisposable
    {
        public static readonly TimeSpan DefaultMaxTimerStep = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan DefaultStaleGraceWindow = TimeSpan.FromMinutes(5);

        private readonly Func<ScheduledClassReminder, Task> _onDueAsync;
        private readonly Func<DateTime> _nowProvider;
        private readonly TimeSpan _maxTimerStep;
        private readonly TimeSpan _staleGraceWindow;
        private readonly object _lock = new();
        private readonly Dictionary<int, ScheduledClassReminder> _reminders = new();
        private Timer? _timer;
        private bool _disposed;

        public InProcessReminderScheduler(
            Func<ScheduledClassReminder, Task> onDueAsync,
            Func<DateTime>? nowProvider = null,
            TimeSpan? maxTimerStep = null,
            TimeSpan? staleGraceWindow = null)
        {
            _onDueAsync = onDueAsync ?? throw new ArgumentNullException(nameof(onDueAsync));
            _nowProvider = nowProvider ?? (() => DateTime.Now);
            _maxTimerStep = maxTimerStep is { TotalMilliseconds: > 0 } step ? step : DefaultMaxTimerStep;
            _staleGraceWindow = staleGraceWindow is { TotalMilliseconds: >= 0 } grace ? grace : DefaultStaleGraceWindow;
        }

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _reminders.Count;
                }
            }
        }

        public void ReplacePlan(IEnumerable<ScheduledClassReminder> reminders)
        {
            ArgumentNullException.ThrowIfNull(reminders);

            lock (_lock)
            {
                if (_disposed) return;

                _reminders.Clear();
                foreach (var reminder in reminders)
                {
                    _reminders[reminder.NotificationId] = reminder;
                }

                RescheduleTimerLocked();
            }
        }

        public void UpsertReminder(ScheduledClassReminder reminder)
        {
            ArgumentNullException.ThrowIfNull(reminder);

            lock (_lock)
            {
                if (_disposed) return;

                _reminders[reminder.NotificationId] = reminder;
                RescheduleTimerLocked();
            }
        }

        public void RemoveRemindersByIds(IEnumerable<int> notificationIds)
        {
            ArgumentNullException.ThrowIfNull(notificationIds);

            lock (_lock)
            {
                if (_disposed) return;

                var removed = false;
                foreach (var id in notificationIds)
                {
                    if (_reminders.Remove(id))
                    {
                        removed = true;
                    }
                }

                if (removed)
                {
                    RescheduleTimerLocked();
                }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                if (_disposed) return;

                _reminders.Clear();
                StopTimerLocked();
            }
        }

        /// <summary>
        /// Przetwarza należne przypomnienia dla bieżącego czasu (pomocnicze również dla testów jednostkowych).
        /// </summary>
        public async Task ProcessDueRemindersAsync()
        {
            List<ScheduledClassReminder> due;
            lock (_lock)
            {
                if (_disposed || _reminders.Count == 0)
                {
                    StopTimerLocked();
                    return;
                }

                var now = _nowProvider();
                var staleCutoff = now - _staleGraceWindow;
                due = new List<ScheduledClassReminder>();
                var staleIds = new List<int>();

                foreach (var (id, reminder) in _reminders)
                {
                    if (reminder.TriggerAt < staleCutoff)
                    {
                        staleIds.Add(id);
                    }
                    else if (reminder.TriggerAt <= now)
                    {
                        due.Add(reminder);
                    }
                }

                foreach (var id in staleIds)
                {
                    _reminders.Remove(id);
                }

                foreach (var item in due)
                {
                    _reminders.Remove(item.NotificationId);
                }

                RescheduleTimerLocked();
            }

            due.Sort((a, b) => a.TriggerAt.CompareTo(b.TriggerAt));

            foreach (var reminder in due)
            {
                try
                {
                    await _onDueAsync(reminder).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[InProcessReminderScheduler] Błąd obsługi przypomnienia {reminder.RequestId}: {ex.Message}");
                }
            }
        }

        private void OnTimerTick(object? state)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await ProcessDueRemindersAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[InProcessReminderScheduler] Nieobsłużony wyjątek timera: {ex.Message}");
                }
            });
        }

        private void RescheduleTimerLocked()
        {
            if (_disposed) return;

            if (_reminders.Count == 0)
            {
                StopTimerLocked();
                return;
            }

            DateTime earliest = DateTime.MaxValue;
            foreach (var reminder in _reminders.Values)
            {
                if (reminder.TriggerAt < earliest)
                {
                    earliest = reminder.TriggerAt;
                }
            }

            var now = _nowProvider();
            var delay = earliest - now;
            if (delay <= TimeSpan.Zero)
            {
                // Krótkie opóźnienie, aby nie wywoływać synchronicznie pod zamkiem.
                delay = TimeSpan.FromMilliseconds(50);
            }
            else if (delay > _maxTimerStep)
            {
                // Ograniczamy pojedynczy krok timera (np. 30 min), aby dobrze reagować po uśpieniu systemu.
                delay = _maxTimerStep;
            }

            if (_timer == null)
            {
                _timer = new Timer(OnTimerTick, null, delay, Timeout.InfiniteTimeSpan);
            }
            else
            {
                _timer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }

        private void StopTimerLocked()
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _reminders.Clear();
                _timer?.Dispose();
                _timer = null;
            }
        }
    }
}
