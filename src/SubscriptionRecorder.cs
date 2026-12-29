using System;
using System.Globalization;
using System.Text;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SubTimeRelogin;

/// <summary>
/// 点月卡剩余时间记录与显示。
/// 每次登录后在角色选择界面读取国服客户端的月卡/点卡剩余秒数并写入配置；
/// 在服务器信息栏显示到期时间，悬停显示剩余时长与游玩时长统计。
/// </summary>
internal sealed unsafe class SubscriptionRecorder : IDisposable
{
    private const string DtrTitle = "SubTimeRelogin-SubTime";
    private const string RechargeUrl = "https://pay.sdo.com/item/GWPAY-100001900";
    private const string TitleMenuAddon = "_TitleMenu";
    private const string CharaSelectAddon = "_CharaSelectListMenu";
    /// <summary>国服角色选择界面右下角的原生剩余时间文本 Addon。</summary>
    private const string CharaSelectRemainAddon = "_CharaSelectRemain";
    /// <summary>_CharaSelectRemain 里显示「剩余天数: 0天　剩余时长: 666分钟」的文本节点 id。</summary>
    private const uint CharaSelectRemainTextNodeId = 7;

    private readonly Configuration config;
    private readonly IDtrBarEntry? dtrEntry;
    private readonly Action openConfig;
    private readonly PlaytimeStore playtime;
    private bool capturedThisSession;
    private bool disposed;

    public SubscriptionRecorder(Configuration config, Action openConfig, string configDirectory)
    {
        this.config = config;
        this.openConfig = openConfig;
        this.playtime = new PlaytimeStore(configDirectory);

        try
        {
            this.dtrEntry = Services.DtrBar.Get(DtrTitle, "点月卡剩余");
            if (this.dtrEntry != null)
            {
                this.dtrEntry.OnClick = this.OnDtrClick;
                this.dtrEntry.Shown = false;
            }
        }
        catch (Exception ex)
        {
            Services.Log.Warning($"[SubTimeRelogin] 创建服务器信息栏条目失败: {ex.Message}");
        }

        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, TitleMenuAddon, this.OnAddonUpdate);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, TitleMenuAddon, this.OnAddonUpdate);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, CharaSelectAddon, this.OnAddonUpdate);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, CharaSelectAddon, this.OnAddonUpdate);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, CharaSelectRemainAddon, this.OnAddonUpdate);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostDraw, CharaSelectRemainAddon, this.OnAddonUpdate);
    }

    public SubscriptionRecord? Current => this.config.GetBestRecord();

    public PlaytimeSummary PlaytimeSummary => this.playtime.GetSummary();

    public void StartPlaytime() => this.playtime.StartSession();

    public void TickPlaytime()
    {
        try { this.playtime.Tick(); }
        catch (Exception ex) { Services.Log.Debug($"[SubTimeRelogin] 游玩时长统计异常: {ex.Message}"); }
    }

    public void StopPlaytime() => this.playtime.EndSession();

    public bool HasActiveMonthCard
    {
        get
        {
            var record = this.config.GetBestRecord();
            if (record is null || record.RecordedAt == DateTime.MinValue) return false;
            if (record.MonthCardSeconds <= 0) return false;
            return record.MonthCardExpiry is not null && record.MonthCardExpiry.Value > DateTime.Now;
        }
    }

    public bool Capture(ulong contentId)
    {
        if (!SubscriptionReader.TryRead(out var monthSeconds, out var pointSeconds))
            return false;

        if (contentId == 0)
            contentId = Services.PlayerState.ContentId;

        var record = new SubscriptionRecord
        {
            RecordedAt = DateTime.Now,
            MonthCardSeconds = monthSeconds,
            PointCardSeconds = pointSeconds,
        };

        if (contentId != 0)
        {
            this.config.Records.TryGetValue(contentId, out var existing);
            if (SubscriptionReader.IsUnchanged(existing, monthSeconds, pointSeconds))
            {
                this.UpdateDtr();
                return true;
            }

            this.config.Records[contentId] = record;
        }

        this.config.AccountRecord = record;
        this.config.Save();
        this.UpdateDtr();
        Services.Log.Information($"[SubTimeRelogin] 记录订阅时间: 月卡 {monthSeconds}s, 点卡 {pointSeconds}s");
        return true;
    }

    public bool CaptureOnFirstLogin()
    {
        if (this.capturedThisSession) return false;
        if (!this.Capture(0)) return false;
        this.capturedThisSession = true;
        return true;
    }

    public void OnLogin(ulong contentId)
    {
        this.config.LastContentId = contentId;
        this.config.Save();
        this.UpdateDtr();
    }

    public void OnLogout() => this.capturedThisSession = false;

    public void Update()
    {
        this.UpdateDtr();
    }

    private void OnDtrClick(DtrInteractionEvent evt)
    {
        if (evt.ClickType == MouseClickType.Right)
        {
            try { Util.OpenLink(RechargeUrl); }
            catch (Exception ex) { Services.Log.Debug($"[SubTimeRelogin] 打开充值页面失败: {ex.Message}"); }
            return;
        }

        this.openConfig();
    }

    private void OnAddonUpdate(AddonEvent type, AddonArgs args)
    {
        this.CaptureOnFirstLogin();

        if (args.AddonName == CharaSelectRemainAddon)
            this.RewriteNativeRemainText();
    }

    /// <summary>
    /// 把国服角色选择界面右下角的原生文本
    /// 「剩余天数: 0天　剩余时长: 666分钟」里的「666分钟」改写成天/小时/分。
    /// 直接写原生 AtkTextNode，不自绘任何界面；原文没有匹配到就原样保留。
    /// 这个节点会被客户端按原生分钟数反复重写，所以在 PostRequestedUpdate / PostDraw 里跟着改。
    /// </summary>
    public void RewriteNativeRemainText()
    {
        if (!this.config.ShowRemainingInTitle) return;

        try
        {
            var addon = AgentHelper.GetAddon(CharaSelectRemainAddon);
            if (addon == null || !addon->IsVisible) return;

            var node = addon->GetTextNodeById(CharaSelectRemainTextNodeId);
            if (node == null) return;

            var native = node->NodeText.ToString();
            if (string.IsNullOrEmpty(native)) return;

            var formatted = RemainTextFormat.FormatNative(native);
            if (formatted == null || formatted == native) return;

            node->SetText(formatted);
        }
        catch (Exception ex)
        {
            Services.Log.Debug($"[SubTimeRelogin] 改写角色选择剩余时间文本失败: {ex.Message}");
        }
    }

    private void UpdateDtr()
    {
        if (this.dtrEntry is null) return;

        try
        {
            if (!this.config.ShowDtrEntry)
            {
                this.dtrEntry.Shown = false;
                return;
            }

            var record = this.config.GetBestRecord();
            if (record is null || record.RecordedAt == DateTime.MinValue)
            {
                this.dtrEntry.Shown = false;
                return;
            }

            if (Services.Condition[ConditionFlag.InCombat])
            {
                this.dtrEntry.Shown = false;
                return;
            }

            var expiry = record.MonthCardExpiry ?? record.PointCardExpiry;
            if (expiry is null)
            {
                this.dtrEntry.Shown = false;
                return;
            }

            var isMonth = record.MonthCardExpiry is not null && record.MonthCardSeconds > 0;
            var label = isMonth ? "月卡" : "点卡";

            var summary = this.playtime.GetSummary();
            var sb = new SeStringBuilder();
            sb.AddUiForeground($"[{label}] ", 25).AddText($"{expiry.Value:MM/dd HH:mm}");
            this.dtrEntry.Text = sb.Build();

            var tip = new SeStringBuilder();
            tip.AddUiForeground($"[{label}] ", 25).AddText($"{expiry.Value:yyyy/MM/dd HH:mm:ss}\n");
            tip.AddUiForeground("[剩余时长] ", 28).AddText(FormatRemaining(expiry.Value - DateTime.Now) + "\n");
            if (record.HasMonthCard)
                tip.AddUiForeground("[月卡剩余] ", 28).AddText(FormatRemaining(record.MonthCardRemaining) + "\n");
            if (record.HasPointCard)
                tip.AddUiForeground("[点卡剩余] ", 28).AddText(FormatRemaining(record.PointCardRemaining) + "\n");
            tip.AddText("\n");
            tip.AddUiForeground("[本日游玩时长] ", 28).AddText(FormatRemaining(summary.Today) + "\n");
            tip.AddUiForeground("[昨日游玩时长] ", 28).AddText(FormatRemaining(summary.Yesterday) + "\n");
            tip.AddUiForeground("[七日游玩时长] ", 28).AddText(FormatRemaining(summary.Last7Days) + "\n");
            tip.AddText($"\n上次记录: {record.RecordedAt:yyyy-MM-dd HH:mm:ss}\n");
            tip.AddText("(左键: 设置界面)\n(右键: 时长充值页面)");
            this.dtrEntry.Tooltip = tip.Build();
            this.dtrEntry.Shown = true;
        }
        catch (Exception ex)
        {
            Services.Log.Debug($"[SubTimeRelogin] 更新服务器信息栏失败: {ex.Message}");
        }
    }

    public static string FormatRemaining(TimeSpan? remaining)
        => TimeFormat.FormatRemaining(remaining);

    public void Dispose()
    {
        if (this.disposed) return;
        this.disposed = true;

        Services.AddonLifecycle.UnregisterListener(this.OnAddonUpdate);
        this.playtime.EndSession();

        if (this.dtrEntry != null)
        {
            try { this.dtrEntry.Remove(); }
            catch (Exception ex) { Services.Log.Debug($"[SubTimeRelogin] 移除服务器信息栏条目失败: {ex.Message}"); }
        }
    }
}
