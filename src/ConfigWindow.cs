using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace SubTimeRelogin;

/// <summary>设置窗口：自动登录策略、自动获取的登录目标、点月卡记录与游玩时长状态。</summary>
internal sealed class ConfigWindow : Window
{
    private readonly Configuration config;
    private readonly AutoLoginController autoLogin;
    private readonly SubscriptionRecorder recorder;
    private readonly Action onChanged;

    public ConfigWindow(Configuration config, AutoLoginController autoLogin, SubscriptionRecorder recorder, Action onChanged)
        : base("SubTimeRelogin 设置###SubTimeReloginConfig")
    {
        this.config = config;
        this.autoLogin = autoLogin;
        this.recorder = recorder;
        this.onChanged = onChanged;
        this.SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 360),
            MaximumSize = new Vector2(1100, 1100),
        };
    }

    public override void Draw()
    {
        ImGui.TextColored(new Vector4(0.6f, 0.85f, 1f, 1f), "自动登录");
        ImGui.Spacing();

        // 三档策略（默认：仅在有月卡时）。
        var policy = (int)this.config.AutoLoginPolicy;
        if (ImGui.RadioButton("禁用自动登录##str_policy_off", ref policy, (int)AutoLoginPolicy.Disabled))
            this.SetPolicy((AutoLoginPolicy)policy);
        if (ImGui.RadioButton("启用自动登录（总是登录进游戏）##str_policy_on", ref policy, (int)AutoLoginPolicy.Always))
            this.SetPolicy((AutoLoginPolicy)policy);
        if (ImGui.RadioButton("仅在有月卡时自动登录（默认）：月卡直接登录进游戏，只有点卡则只打开角色选择##str_policy_month", ref policy, (int)AutoLoginPolicy.MonthCardOnly))
            this.SetPolicy((AutoLoginPolicy)policy);

        ImGui.TextDisabled($"当前：{this.autoLogin.StatusDescription}");

        ImGui.Spacing();
        var target = this.config.AutoLoginTarget;
        if (target is null || !target.IsValid)
        {
            ImGui.TextColored(new Vector4(1f, 0.85f, 0.4f, 1f), "登录目标：尚未获取");
            ImGui.TextWrapped("下次进入标题界面会自动打开角色选择界面，等你手动选择一次角色；选好后插件会记住它，之后掉线按上面的策略自动登回这个角色。");
        }
        else
        {
            ImGui.TextUnformatted($"登录目标（自动获取）：{target.CharacterName} @ {target.WorldName}");
            ImGui.TextDisabled($"记录时间 {target.RecordedAt:yyyy-MM-dd HH:mm:ss}；之后你在游戏里切到别的角色登录会自动更新。");
            ImGui.SameLine();
            if (ImGui.SmallButton("清除目标##str_cleartarget"))
            {
                this.config.AutoLoginTarget = null;
                this.onChanged();
                this.autoLogin.NotifyPolicyChanged();
            }
        }

        var ignoreLock = this.config.IgnoreLoginLock;
        if (ImGui.Checkbox("忽略「请稍后再试」登录锁##str_lock", ref ignoreLock))
        {
            this.config.IgnoreLoginLock = ignoreLock;
            this.onChanged();
        }

        var autoConfirm = this.config.AutoConfirmLogin;
        if (ImGui.Checkbox("自动确认登录提示框##str_confirm", ref autoConfirm))
        {
            this.config.AutoConfirmLogin = autoConfirm;
            this.onChanged();
        }

        ImGui.Separator();
        ImGui.TextColored(new Vector4(0.6f, 0.85f, 1f, 1f), "点月卡与游玩时长");
        var showDtr = this.config.ShowDtrEntry;
        if (ImGui.Checkbox("服务器信息栏显示到期时间##str_dtr", ref showDtr))
        {
            this.config.ShowDtrEntry = showDtr;
            this.onChanged();
        }
        var showTitle = this.config.ShowRemainingInTitle;
        if (ImGui.Checkbox("角色选择界面剩余时间改用 天/小时/分 显示##str_title", ref showTitle))
        {
            this.config.ShowRemainingInTitle = showTitle;
            this.onChanged();
        }

        var record = this.config.GetBestRecord();
        if (record is null || record.RecordedAt == DateTime.MinValue)
        {
            ImGui.TextWrapped("暂无记录：请先在角色选择界面停留，或登录一次游戏。");
        }
        else
        {
            ImGui.TextUnformatted($"上次记录：{record.RecordedAt:yyyy-MM-dd HH:mm:ss}");
            if (record.MonthCardExpiry is { } me)
                ImGui.TextUnformatted($"月卡剩余：{SubscriptionRecorder.FormatRemaining(record.MonthCardRemaining)}（到期 {me:yyyy-MM-dd HH:mm:ss}）");
            else
                ImGui.TextUnformatted("月卡剩余：无");
            if (record.PointCardExpiry is { } pe)
                ImGui.TextUnformatted($"点卡剩余：{SubscriptionRecorder.FormatRemaining(record.PointCardRemaining)}（到期 {pe:yyyy-MM-dd HH:mm:ss}）");
            else
                ImGui.TextUnformatted("点卡剩余：无");
        }

        var summary = this.recorder.PlaytimeSummary;
        ImGui.TextUnformatted($"本日游玩：{SubscriptionRecorder.FormatRemaining(summary.Today)}");
        ImGui.TextUnformatted($"昨日游玩：{SubscriptionRecorder.FormatRemaining(summary.Yesterday)}");
        ImGui.TextUnformatted($"七日游玩：{SubscriptionRecorder.FormatRemaining(summary.Last7Days)}");

        ImGui.Separator();
        if (ImGui.Button("立即读取一次"))
        {
            var ok = this.recorder.Capture(0);
            Services.Log.Information($"[SubTimeRelogin] 手动读取: {(ok ? "成功" : "失败（不在角色选择界面？）")}");
        }
        ImGui.SameLine();
        if (ImGui.Button("清除订阅记录"))
        {
            this.config.Records.Clear();
            this.config.AccountRecord = null;
            this.onChanged();
        }
        ImGui.SameLine();
        ImGui.TextUnformatted("设置会自动保存");
    }

    private void SetPolicy(AutoLoginPolicy policy)
    {
        this.config.AutoLoginPolicy = policy;
        this.onChanged();
        this.autoLogin.NotifyPolicyChanged();
    }
}
