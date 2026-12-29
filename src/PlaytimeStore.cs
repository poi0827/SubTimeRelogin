using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubTimeRelogin;

/// <summary>
/// 游玩时长存储。文件为插件配置目录下的 PlaytimeData.v2.json：
///   { "Version": 2, "DailyTotals": { "20261224": ticks }, "ActiveSessions": { "pid:start": { ProcessID, StartUTCTicks, LastHeartbeatUTCTicks } } }
/// 只读写本插件自己的配置目录。
/// </summary>
internal sealed class PlaytimeStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly string storePath;
    private readonly int pid;
    private readonly string sessionKey;
    private readonly DateTime sessionStartedUtc;
    private PlaytimeData data = new();
    private DateTime lastPersistUtc = DateTime.MinValue;

    private sealed class PlaytimeData
    {
        public int Version { get; set; } = 2;
        public Dictionary<int, long> DailyTotals { get; set; } = new();
        public Dictionary<string, SessionLease> ActiveSessions { get; set; } = new();
    }

    public PlaytimeStore(string configDirectory)
    {
        Directory.CreateDirectory(configDirectory);
        this.storePath = Path.Combine(configDirectory, "PlaytimeData.v2.json");
        this.pid = Environment.ProcessId;
        this.sessionStartedUtc = DateTime.UtcNow;
        this.sessionKey = $"{this.pid}:{this.sessionStartedUtc.Ticks}";
        this.Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(this.storePath))
            {
                var text = File.ReadAllText(this.storePath);
                this.data = JsonSerializer.Deserialize<PlaytimeData>(text, JsonOptions) ?? new PlaytimeData();
            }
        }
        catch
        {
            this.data = new PlaytimeData();
        }
    }

    private void Save(bool force = true)
    {
        var now = DateTime.UtcNow;
        if (!force && (now - this.lastPersistUtc).TotalSeconds < 5)
            return;

        try
        {
            var tmp = this.storePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this.data, JsonOptions));
            File.Move(tmp, this.storePath, true);
            this.lastPersistUtc = now;
        }
        catch
        {
            // 存储失败不打断游戏
        }
    }

    public void StartSession()
    {
        var now = DateTime.UtcNow.Ticks;
        this.data.ActiveSessions[this.sessionKey] = new SessionLease
        {
            ProcessID = this.pid,
            StartUTCTicks = now,
            LastHeartbeatUTCTicks = now,
        };
        this.Save(true);
    }

    /// <summary>每秒调用：把本进程自上次心跳以来的在线时长累计到当天。</summary>
    public void Tick()
    {
        if (!this.data.ActiveSessions.TryGetValue(this.sessionKey, out var lease))
        {
            this.StartSession();
            lease = this.data.ActiveSessions[this.sessionKey];
        }

        var now = DateTime.UtcNow;
        var day = int.Parse(DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var delta = now.Ticks - lease.LastHeartbeatUTCTicks;

        // 休眠/时钟跳变防御：只接受 0 < delta <= 2 分钟的增量。
        if (delta > 0 && delta <= TimeSpan.TicksPerMinute * 2)
        {
            this.data.DailyTotals.TryGetValue(day, out var cur);
            this.data.DailyTotals[day] = cur + delta;
        }

        lease.LastHeartbeatUTCTicks = now.Ticks;
        this.Save(false);
    }

    public void EndSession()
    {
        // 退出前把最后一段算进去。
        if (this.data.ActiveSessions.TryGetValue(this.sessionKey, out var lease))
        {
            var now = DateTime.UtcNow;
            var day = int.Parse(DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            var delta = now.Ticks - lease.LastHeartbeatUTCTicks;
            if (delta > 0 && delta <= TimeSpan.TicksPerMinute * 2)
            {
                this.data.DailyTotals.TryGetValue(day, out var cur);
                this.data.DailyTotals[day] = cur + delta;
            }
            this.data.ActiveSessions.Remove(this.sessionKey);
            this.Save(true);
        }
    }

    public TimeSpan TodayDuration()
    {
        var day = int.Parse(DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return this.data.DailyTotals.TryGetValue(day, out var ticks) ? TimeSpan.FromTicks(ticks) : TimeSpan.Zero;
    }

    public PlaytimeSummary GetSummary()
    {
        var today = DateTime.Now.Date;
        var sum = (DateTime from, DateTime toExclusive) =>
        {
            long ticks = 0;
            for (var d = from; d < toExclusive; d = d.AddDays(1))
            {
                var key = int.Parse(d.ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                if (this.data.DailyTotals.TryGetValue(key, out var t)) ticks += t;
            }
            return TimeSpan.FromTicks(ticks);
        };

        long total = 0;
        foreach (var t in this.data.DailyTotals.Values) total += Math.Max(0, t);

        return new PlaytimeSummary(
            sum(today, today.AddDays(1)),
            sum(today.AddDays(-1), today),
            sum(today.AddDays(-6), today.AddDays(1)),
            TimeSpan.FromTicks(total));
    }

    public IReadOnlyDictionary<int, long> RawDailyTotals => this.data.DailyTotals;
}
