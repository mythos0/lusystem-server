using System.Collections.Concurrent;

namespace LuServer.Core;

/// <summary>
/// Device registry + per-device signed event queues with long-poll support.
/// Event envelopes are prebuilt at enqueue time (org.json canonical payload is
/// frozen into the signature), then served raw to the client.
/// </summary>
public sealed class DeviceRegistry
{
    private readonly ConcurrentDictionary<string, Device> _devices = new();
    private readonly ConcurrentDictionary<string, List<PendingEvent>> _queues = new();
    private readonly ConcurrentDictionary<string, long> _cursors = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> _deliveredItems = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _eventIds = new();
    private readonly object _idLock = new();
    private long _eventCounter;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _wakeups = new();

    public Log Log { get; }
    public Func<string, Device>? OnDeviceHello { get; set; }

    public DeviceRegistry(Log log) { Log = log; }

    public IEnumerable<Device> All => _devices.Values.OrderByDescending(d => d.LastSeen);

    public Device Touch(string deviceId, string playerName, string deviceInfo)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var d = _devices.GetOrAdd(deviceId, id => new Device
        {
            DeviceId = id,
            FirstSeen = now
        });
        d.LastSeen = now;
        if (!string.IsNullOrWhiteSpace(playerName)) d.PlayerName = playerName;
        if (!string.IsNullOrWhiteSpace(deviceInfo)) d.DeviceInfo = deviceInfo;
        return d;
    }

    public Device? Get(string deviceId) => _devices.TryGetValue(deviceId, out var d) ? d : null;

    public void MarkSeen(string deviceId)
    {
        if (_devices.TryGetValue(deviceId, out var d))
            d.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public void SetStatus(string deviceId, string status)
    {
        if (_devices.TryGetValue(deviceId, out var d))
        {
            d.Status = status;
            d.LastStatusTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    public void SetSession(string deviceId, long ts2)
    {
        if (_devices.TryGetValue(deviceId, out var d))
        {
            d.SessionTs2 = ts2;
            d.SessionValid = true;
        }
    }

    public void DropSession(string deviceId)
    {
        if (_devices.TryGetValue(deviceId, out var d)) d.SessionValid = false;
    }

    // ------------------------------------------------------------------
    // Event queues
    // ------------------------------------------------------------------

    /// <summary>Enqueue a signed event to one device (deviceId != null) or all known devices.</summary>
    public List<string> Enqueue(string? deviceId, string type, string payload, Func<Device, bool>? deviceFilter = null)
    {
        var targets = deviceId == null
            ? _devices.Values.Where(d => deviceFilter == null || deviceFilter(d)).Select(d => d.DeviceId).ToList()
            : new List<string> { deviceId };
        var sent = new List<string>();
        foreach (var t in targets)
        {
            long numeric;
            lock (_idLock) { numeric = ++_eventCounter; }
            var env = Lxa.BuildEventEnvelope(numeric, t, type, payload, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var q = _queues.GetOrAdd(t, _ => new List<PendingEvent>());
            lock (q)
            {
                q.Add(new PendingEvent
                {
                    NumericId = numeric,
                    EventId = numeric.ToString(),
                    DeviceId = t,
                    Type = type,
                    Payload = payload,
                    Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Envelope = env
                });
            }
            Wake(t);
            sent.Add(t);
        }
        return sent;
    }

    /// <summary>Long-poll: events with numeric id &gt; since; waits up to waitMs for new ones.</summary>
    public async Task<List<PendingEvent>> PollAsync(string deviceId, long since, int waitMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + waitMs;
        while (true)
        {
            var q = _queues.GetOrAdd(deviceId, _ => new List<PendingEvent>());
            List<PendingEvent> due;
            lock (q)
            {
                due = q.Where(e => e.NumericId > since && !e.Acked).OrderBy(e => e.NumericId).ToList();
            }
            if (due.Count > 0) return due;

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return new List<PendingEvent>();

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _wakeups[deviceId] = tcs;
            try
            {
                var winner = await Task.WhenAny(tcs.Task, Task.Delay(Math.Min((int)remaining, 1000), ct));
                if (winner == tcs.Task) { /* new event, loop immediately */ }
            }
            finally { _wakeups.TryRemove(deviceId, out _); }
        }
    }

    private void Wake(string deviceId)
    {
        if (_wakeups.TryGetValue(deviceId, out var tcs))
            tcs.TrySetResult(true);
    }

    public void Ack(string deviceId, List<long> numericIds)
    {
        var q = _queues.GetOrAdd(deviceId, _ => new List<PendingEvent>());
        lock (q)
        {
            foreach (var e in q)
                if (numericIds.Contains(e.NumericId)) e.Acked = true;
            // compact fully-acked head events older than 10 minutes
            var keep = q.Where(e => !e.Acked || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - e.Ts < 600_000).ToList();
            if (keep.Count != q.Count) { q.Clear(); q.AddRange(keep); }
        }
    }

    public long MaxDelivered(string deviceId, string itemId)
    {
        if (_deliveredItems.TryGetValue(deviceId, out var m) && m.TryGetValue(itemId, out var v)) return v;
        return 0;
    }

    public void MarkDelivered(string deviceId, string itemId, int version)
    {
        var m = _deliveredItems.GetOrAdd(deviceId, _ => new ConcurrentDictionary<string, int>());
        m[itemId] = Math.Max(version, m.GetValueOrDefault(itemId));
    }
}
