using System;
using System.Collections.Generic;
using System.Linq;

namespace AssettoServer.Server.Driving;

/// <summary>Why a driver's money changed: the reasons the ranking server knows (MONEY_REASONS)</summary>
public static class MoneyReasons
{
    public const string Ticket = "ticket";
    public const string Escape = "escape";
    public const string Distance = "distance";
    public const string Streak = "streak";
    public const string Reward = "reward";
    public const string Contact = "contact";
    public const string Other = "other";

    /// <summary>Earned in small amounts all the time: one entry per driver until it is sent</summary>
    public static bool Coalesces(string reason) => reason is Distance or Streak;
}

/// <summary>A change of a driver's money for the central wallet (ACGarage Online), in driving.json until the ranking server took it</summary>
public sealed class MoneyEntry
{
    /// <summary>Driver key (Steam ID): the report carries the driver id</summary>
    public string Driver { get; set; } = "";
    public long Delta { get; set; }
    public string Reason { get; set; } = MoneyReasons.Other;
    /// <summary>Unique per server forever: the ranking server applies an entry once per server and tx</summary>
    public string Tx { get; set; } = "";
}

/// <summary>
/// Official servers: the money entries not acknowledged by the ranking server yet (DrivingData.PendingMoney, the same
/// list). Small amounts of one driver and reason add up in one entry until it is sent; an entry sent once is never
/// changed again (the ranking server may have it: a resend must be the same, with the same tx), later money starts a
/// new one. Entries read from driving.json count as sent: one may have gone out just before the stop. Not thread safe:
/// callers hold DrivingService's lock.
/// </summary>
public sealed class MoneyLedger
{
    /// <summary>The most one entry may move either way (the ranking server's MONEY_MAX)</summary>
    public const long MaxDelta = 1_000_000_000;

    private readonly List<MoneyEntry> _entries;
    // Made since the start and not sent yet: the entry the next small amount of this driver and reason goes into
    private readonly Dictionary<(string Driver, string Reason), MoneyEntry> _open = new();
    // In a report not answered yet
    private readonly HashSet<string> _inFlight = new();
    // When an entry first went out in a report (resends keep it): the ranking server may have it from then on
    private readonly Dictionary<string, long> _firstSent = new();

    public MoneyLedger(List<MoneyEntry> entries)
    {
        _entries = entries;
        // Read from driving.json: may have gone out at any time before
        foreach (var e in entries) _firstSent[e.Tx] = long.MinValue;
    }

    public IReadOnlyList<MoneyEntry> Entries => _entries;

    /// <summary>Entries waiting for a report</summary>
    public int Queued => _entries.Count - _inFlight.Count;

    /// <summary>Unique without a counter that a lost driving.json would start again</summary>
    public static string NewTx() => Guid.NewGuid().ToString("N");

    public void Add(string driver, long delta, string reason)
    {
        if (delta == 0) return;
        bool coalesces = MoneyReasons.Coalesces(reason);
        if (coalesces && _open.TryGetValue((driver, reason), out var open) && Math.Abs(open.Delta + delta) <= MaxDelta)
        {
            open.Delta += delta;
            return;
        }

        while (delta != 0)
        {
            long part = Math.Clamp(delta, -MaxDelta, MaxDelta);
            delta -= part;
            var entry = new MoneyEntry { Driver = driver, Delta = part, Reason = reason, Tx = NewTx() };
            _entries.Add(entry);
            if (coalesces) _open[(driver, reason)] = entry;
        }
    }

    /// <summary>The oldest entries not in a report, at most <paramref name="max"/>: in flight from now on, and never changed again</summary>
    public MoneyEntry[] Take(int max, long now)
    {
        var taken = _entries.Where(e => !_inFlight.Contains(e.Tx)).Take(Math.Max(0, max)).ToArray();
        foreach (var e in taken)
        {
            _inFlight.Add(e.Tx);
            _firstSent.TryAdd(e.Tx, now);
            if (_open.TryGetValue((e.Driver, e.Reason), out var open) && open == e) _open.Remove((e.Driver, e.Reason));
        }
        return taken;
    }

    /// <summary>The report did not reach the ranking server: these go again, the same</summary>
    public void Restore(IEnumerable<string> txs)
    {
        foreach (string tx in txs) _inFlight.Remove(tx);
    }

    /// <summary>The ranking server took the report: these are done. Returns them with the time they first went out (long.MinValue: before the start)</summary>
    public List<(MoneyEntry Entry, long FirstSentAt)> Acknowledge(IEnumerable<string> txs)
    {
        var done = new HashSet<string>();
        foreach (string tx in txs)
        {
            if (_inFlight.Remove(tx)) done.Add(tx);
        }

        var acknowledged = new List<(MoneyEntry, long)>();
        _entries.RemoveAll(e =>
        {
            if (!done.Contains(e.Tx)) return false;
            acknowledged.Add((e, _firstSent.GetValueOrDefault(e.Tx, long.MinValue)));
            _firstSent.Remove(e.Tx);
            return true;
        });
        return acknowledged;
    }

    /// <summary>The driver's money not in the central wallet yet, as far as this server knows (entries in flight count)</summary>
    public long Pending(string driver)
    {
        long sum = 0;
        foreach (var e in _entries)
        {
            if (e.Driver == driver) sum += e.Delta;
        }
        return sum;
    }

    /// <summary>
    /// The driver's money in entries a central wallet answer from <paramref name="answeredAt"/> can't have: never sent,
    /// or first sent after it. <paramref name="unsure"/>: the driver also has entries sent by then and not acknowledged
    /// (in a report, back in the queue after a lost reply, or read from driving.json), which the answer may or may not have
    /// </summary>
    public long NotIn(string driver, long answeredAt, out bool unsure)
    {
        long sum = 0;
        unsure = false;
        foreach (var e in _entries)
        {
            if (e.Driver != driver) continue;
            if (_firstSent.TryGetValue(e.Tx, out long firstSentAt) && firstSentAt <= answeredAt) unsure = true;
            else sum += e.Delta;
        }
        return sum;
    }
}
