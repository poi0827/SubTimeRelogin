using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace SubTimeRelogin;

/// <summary>一条已记录的账号/角色订阅快照。</summary>
public sealed class SubscriptionRecord
{
    public DateTime RecordedAt { get; set; } = DateTime.MinValue;

    /// <summary>月卡剩余秒数（0 = 没有月卡）。</summary>
    public long MonthCardSeconds { get; set; }

    /// <summary>点卡剩余秒数（0 = 没有点卡）。</summary>
    public long PointCardSeconds { get; set; }

    public bool HasMonthCard => MonthCardSeconds > 0;
    public bool HasPointCard => PointCardSeconds > 0;

    public DateTime? MonthCardExpiry => RecordedAt == DateTime.MinValue || MonthCardSeconds <= 0
        ? null
        : RecordedAt.AddSeconds(MonthCardSeconds);

    public DateTime? PointCardExpiry => RecordedAt == DateTime.MinValue || PointCardSeconds <= 0
        ? null
        : RecordedAt.AddSeconds(PointCardSeconds);

    public TimeSpan? MonthCardRemaining
    {
        get
        {
            var expiry = MonthCardExpiry;
            if (expiry == null) return null;
            var left = expiry.Value - DateTime.Now;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public TimeSpan? PointCardRemaining
    {
        get
        {
            var expiry = PointCardExpiry;
            if (expiry == null) return null;
            var left = expiry.Value - DateTime.Now;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public bool SameAs(long monthSeconds, long pointSeconds)
        => MonthCardSeconds == monthSeconds && PointCardSeconds == pointSeconds;

    public SubscriptionRecord Clone() => new()
    {
        RecordedAt = RecordedAt,
        MonthCardSeconds = MonthCardSeconds,
        PointCardSeconds = PointCardSeconds,
    };
}

/// <summary>自动登录的目标：最近一次手动选择（或自动登录成功）的角色，由插件自动获取。</summary>
public sealed class LoginTarget
{
    public uint WorldId { get; set; }
    public string WorldName { get; set; } = string.Empty;
    public string CharacterName { get; set; } = string.Empty;

    /// <summary>角色 ContentId，用于在角色选择界面按角色精确匹配。</summary>
    public ulong ContentId { get; set; }

    /// <summary>记录时的当前所在服务器（跨服传送时用它）。</summary>
    public uint CurrentWorldId { get; set; }

    public DateTime RecordedAt { get; set; } = DateTime.MinValue;

    public bool IsValid => WorldId != 0 && !string.IsNullOrWhiteSpace(CharacterName);
}

/// <summary>自动登录策略（默认：仅在有月卡时）。</summary>
public enum AutoLoginPolicy
{
    /// <summary>禁用：不自动登录、也不自动进入角色选择。</summary>
    Disabled = 0,
    /// <summary>启用：回到标题界面/掉线后总是自动登录已记录的角色。</summary>
    Always = 1,
    /// <summary>仅在有月卡时：月卡仍有剩余才自动登录已记录的角色；只有点卡时只自动打开角色选择界面。</summary>
    MonthCardOnly = 2,
}

/// <summary>自动登录策略判定（纯逻辑，便于测试）。</summary>
public static class AutoLoginPolicyEvaluator
{
    /// <summary>
    /// 是否应该自动登录（进入角色选择并选中角色登录）。
    ///   Disabled      → 从不；
    ///   Always        → 总是；
    ///   MonthCardOnly → 最近一次记录的月卡仍有剩余时间（到期时间晚于 now）。
    /// 点卡剩余不算「有月卡」。
    /// </summary>
    public static bool ShouldAutoLogin(AutoLoginPolicy policy, SubscriptionRecord? bestRecord, DateTime now)
    {
        switch (policy)
        {
            case AutoLoginPolicy.Disabled:
                return false;
            case AutoLoginPolicy.Always:
                return true;
            case AutoLoginPolicy.MonthCardOnly:
                return HasActiveMonthCard(bestRecord, now);
            default:
                return false;
        }
    }

    /// <summary>月卡是否还有剩余（没有记录 / 过期 / 只有点卡都算没有月卡）。</summary>
    public static bool HasActiveMonthCard(SubscriptionRecord? bestRecord, DateTime now)
    {
        if (bestRecord is null || bestRecord.RecordedAt == DateTime.MinValue) return false;
        if (bestRecord.MonthCardSeconds <= 0) return false;
        return bestRecord.MonthCardExpiry is { } expiry && expiry > now;
    }

    /// <summary>
    /// 「仅在有月卡时」策略下是否应该进入角色选择界面（不登录）：
    /// 月卡有剩余 → 直接按 ShouldAutoLogin 自动登录；
    /// 月卡无剩余但点卡仍有剩余 → 只自动打开角色选择界面，让玩家自己选角色。
    /// </summary>
    public static bool ShouldOpenCharacterSelectOnly(SubscriptionRecord? bestRecord, DateTime now)
    {
        if (HasActiveMonthCard(bestRecord, now)) return false;
        if (bestRecord is null || bestRecord.RecordedAt == DateTime.MinValue) return false;
        if (bestRecord.PointCardSeconds <= 0) return false;
        return bestRecord.PointCardExpiry is { } expiry && expiry > now;
    }
}

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // ── 自动登录 ────────────────────────────────────────────────
    /// <summary>自动登录策略，默认仅在有月卡时。</summary>
    public AutoLoginPolicy AutoLoginPolicy { get; set; } = AutoLoginPolicy.MonthCardOnly;

    /// <summary>
    /// 自动记录的登录目标（最近一次手动选择的角色）。
    /// 为 null 时：下次进标题界面会自动进入角色选择界面，等玩家手动选择角色。
    /// </summary>
    public LoginTarget? AutoLoginTarget { get; set; }

    /// <summary>登录失败时重试间隔（秒）。</summary>
    public int RetryIntervalSeconds { get; set; } = 10;

    /// <summary>最大尝试次数，0 = 不限。</summary>
    public int MaxLoginAttempts { get; set; } = 0;

    /// <summary>自动登录前清掉「请稍后再试」登录锁。</summary>
    public bool IgnoreLoginLock { get; set; } = true;

    /// <summary>等登录确认框（SelectYesno）出现时自动点「是」。</summary>
    public bool AutoConfirmLogin { get; set; } = true;

    // ── 点月卡 / 时长记录 ──────────────────────────────────────
    /// <summary>在服务器信息栏显示点月卡到期时间。</summary>
    public bool ShowDtrEntry { get; set; } = true;

    /// <summary>把角色选择界面的原生剩余时间文本改成 天/小时/分 显示。</summary>
    public bool ShowRemainingInTitle { get; set; } = true;

    /// <summary>账号级（最近一次）的剩余时间快照。</summary>
    public SubscriptionRecord? AccountRecord { get; set; }

    /// <summary>按角色 ContentId 保存的剩余时间快照。</summary>
    public Dictionary<ulong, SubscriptionRecord> Records { get; set; } = new();

    /// <summary>最近一次登录的角色 ContentId。</summary>
    public ulong LastContentId { get; set; }

    [NonSerialized]
    private IDalamudPluginInterface? pluginInterface;

    [NonSerialized]
    private IPluginLog? log;

    public void Initialize(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.log = log;
    }

    public void Save()
    {
        try
        {
            this.pluginInterface?.SavePluginConfig(this);
        }
        catch (Exception ex)
        {
            this.log?.Warning($"[SubTimeRelogin] 保存配置失败: {ex.Message}");
        }
    }

    /// <summary>取记录时间最新的那条快照，作为「当前账号」的有效数据。</summary>
    public SubscriptionRecord? GetBestRecord()
    {
        SubscriptionRecord? best = this.AccountRecord;

        if (this.LastContentId != 0
            && this.Records.TryGetValue(this.LastContentId, out var own)
            && (best is null || own.RecordedAt > best.RecordedAt))
            best = own;

        foreach (var record in this.Records.Values)
            if (best is null || record.RecordedAt > best.RecordedAt)
                best = record;

        return best is not null && best.RecordedAt != DateTime.MinValue ? best : null;
    }
}

/// <summary>一个正在运行的 FFXIV 进程的租约（用于多开游玩时长去重）。</summary>
public sealed class SessionLease
{
    public int ProcessID { get; set; }
    public long StartUTCTicks { get; set; }
    public long LastHeartbeatUTCTicks { get; set; }
}

/// <summary>游玩时长统计结果。</summary>
public readonly record struct PlaytimeSummary(TimeSpan Today, TimeSpan Yesterday, TimeSpan Last7Days, TimeSpan Total);
