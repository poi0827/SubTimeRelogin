using System;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SubTimeRelogin;

/// <summary>
/// 自动登录（登录目标自动获取）：
///   * 没有记住角色时：进入标题界面自动打开角色选择，等玩家手动选人；选完登录后记住该角色；
///   * 已记住角色时，按策略在回到标题界面 / 掉线 / 启动后自动进入角色选择：
///       - 禁用：什么都不做；
///       - 启用：总是自动选中角色并登录进游戏；
///       - 仅在有月卡时（默认）：月卡有剩余 → 直接选中角色登录进游戏；
///                             只有点卡有剩余 → 只自动打开角色选择界面，停在那里等玩家自己选。
/// </summary>
internal sealed unsafe class AutoLoginController : IDisposable
{
    private const string TitleMenuAddon = "_TitleMenu";
    private const string CharaSelectListMenu = "_CharaSelectListMenu";
    private const string SelectYesnoAddon = "SelectYesno";
    private const string DialogueAddon = "Dialogue";

    /// <summary>掉线判定：与国服客户端实测一致（90002 断线 / ServerLogout 类型 2）。</summary>
    private const int DisconnectCode = 90002;
    private const int ServerLogoutType = 2;

    private enum Stage
    {
        Idle,
        /// <summary>已决定要进角色选择（打开中）。</summary>
        OpenCharacterSelect,
        /// <summary>等待角色选择界面出现。</summary>
        WaitCharaSelect,
        /// <summary>已记住角色：切到目标服务器。</summary>
        ResolveWorld,
        /// <summary>已记住角色：选中目标角色。</summary>
        SelectCharacter,
        /// <summary>等待登录确认框并自动点「是」。</summary>
        ConfirmLogin,
        /// <summary>没有记住角色：停在角色选择界面等玩家手动选人。</summary>
        Learning,
    }

    private readonly Configuration config;
    private readonly SubscriptionRecorder recorder;

    private Stage stage = Stage.Idle;

    /// <summary>是否允许当前这次回到标题界面时自动登录（掉线为 true；主动登出为 false，但玩家在设置里改策略后会重新打开）。</summary>
    private bool pendingTrigger = true;

    /// <summary>
    /// 标题界面自动登录已经尝试过、等待玩家回来（不要再每秒重试）。
    /// 回到标题界面（主动登出 / 启动）时清零；玩家登录后清零。
    /// </summary>
    private bool titleAttempted;

    /// <summary>没记住角色时，每次回到标题界面只自动打开一次角色选择，避免和玩家返回标题/退出对着干。</summary>

    /// <summary>是否正在走「自动登录已记住角色」的流程（false 表示 Learning）。</summary>
    private bool loggingIntoTarget;

    private DateTime nextAttemptAt = DateTime.MinValue;
    private DateTime stageDeadline = DateTime.MaxValue;
    private DateTime fallbackAt = DateTime.MaxValue;
    private bool usedTitleButtonFallback;
    private int attemptCount;
    private bool disposed;
    /// <summary>上一帧是否检测到玩家已登录（用于识别「刚刚回到标题界面」）。</summary>
    private bool wasLoggedIn;

    public AutoLoginController(Configuration config, SubscriptionRecorder recorder)
    {
        this.config = config;
        this.recorder = recorder;

        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, TitleMenuAddon, this.OnTitleMenuSetup);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, CharaSelectListMenu, this.OnCharaSelectSetup);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, DialogueAddon, this.OnDialogueSetup);
    }

    /// <summary>设置窗口里显示的文案：当前策略是否允许自动登录及原因。</summary>
    public (bool Allowed, string Reason) EvaluatePolicy()
    {
        var now = DateTime.Now;
        switch (this.config.AutoLoginPolicy)
        {
            case AutoLoginPolicy.Disabled:
                return (false, "已禁用自动登录");
            case AutoLoginPolicy.Always:
                return (true, "已启用：始终自动登录");
            default:
                return AutoLoginPolicyEvaluator.ShouldAutoLogin(this.config.AutoLoginPolicy, this.config.GetBestRecord(), now)
                    ? (true, "仅在有月卡时自动登录：月卡有效")
                    : (false, "仅在有月卡时自动登录：当前月卡无剩余/无记录");
        }
    }

    public bool HasActiveMonthCard()
        => AutoLoginPolicyEvaluator.HasActiveMonthCard(this.config.GetBestRecord(), DateTime.Now);

    /// <summary>「仅在有月卡时」且月卡无剩余、但点卡有剩余：只自动打开角色选择界面，不选角色。</summary>
    public bool ShouldOnlyOpenCharacterSelect()
    {
        if (this.config.AutoLoginPolicy != AutoLoginPolicy.MonthCardOnly) return false;
        return AutoLoginPolicyEvaluator.ShouldOpenCharacterSelectOnly(this.config.GetBestRecord(), DateTime.Now);
    }

    public string StatusDescription
    {
        get
        {
            if (this.config.AutoLoginPolicy == AutoLoginPolicy.Disabled)
                return "已禁用";
            if (this.stage == Stage.Learning)
                return "等待你手动选择角色（选完后会自动记住）";
            if (this.stage != Stage.Idle)
                return $"自动登录中：{this.stage}（第 {this.attemptCount} 次）";
            if (this.ShouldOnlyOpenCharacterSelect())
                return "仅在有月卡时自动登录：当前只有点卡（有剩余）→ 只自动打开角色选择界面";
            return this.EvaluatePolicy().Reason;
        }
    }

    public void OnTitleMenuSetup(AddonEvent type, AddonArgs args)
    {
        // 每次回到标题界面（启动完成、登出、掉线回到标题）都重新允许尝试一次。
        this.pendingTrigger = this.config.AutoLoginPolicy != AutoLoginPolicy.Disabled;
        this.titleAttempted = false;
        this.nextAttemptAt = DateTime.MinValue;
    }

    /// <summary>设置窗口切换策略/清除目标后调用：在标题界面时立刻生效，不等下次重进。</summary>
    public void NotifyPolicyChanged()
    {
        if (this.stage != Stage.Idle)
        {
            if (this.config.AutoLoginPolicy == AutoLoginPolicy.Disabled
                || (this.loggingIntoTarget && !this.EvaluatePolicy().Allowed))
            {
                this.pendingTrigger = false;
                this.Reset("策略已更新");
            }

            return;
        }

        if (this.config.AutoLoginPolicy == AutoLoginPolicy.Disabled) return;
        if (Services.ClientState.IsLoggedIn) return;
        if (!AgentHelper.IsAddonReady(TitleMenuAddon)) return;

        // 玩家就在标题界面改了策略：重新给一次机会。
        this.pendingTrigger = true;
        this.titleAttempted = false;
        this.nextAttemptAt = DateTime.MinValue;
    }

    public void OnCharaSelectSetup(AddonEvent type, AddonArgs args)
    {
        // 界面就绪后由 Update 状态机接管；这里只把等待时间提前。
        if (this.stage is Stage.OpenCharacterSelect or Stage.WaitCharaSelect)
        {
            this.nextAttemptAt = DateTime.Now.AddMilliseconds(250);
        }
    }

    private void OnDialogueSetup(AddonEvent type, AddonArgs args)
    {
        // 只在「自动登录进游戏」的流程里才点 Dialogue 的确认；只开到角色选择界面时（点卡）什么都不点。
        // 排队提示出现时一律不点。
        if (this.stage == Stage.Idle) return;
        if (!this.loggingIntoTarget) return;
        if (!this.config.AutoConfirmLogin) return;
        if (AgentHelper.IsQueueDialogShowing()) return;

        var dialogue = AgentHelper.GetAddon(DialogueAddon);
        if (AgentHelper.IsAddonReady(dialogue))
            AgentHelper.ClickButton(dialogue, 4);
    }

    public void OnLogin()
    {
        // 玩家手动选人（或自动登录成功）都会走到这里：把当前角色记为下次的默认登录目标。
        this.RecordLoginTarget();
        this.Reset("登录成功");
        this.wasLoggedIn = true;
    }

    public void OnLogout(int type, int code)
    {
        var isDisconnect = code == DisconnectCode || type == ServerLogoutType;
        this.Reset(string.Empty);

        // 无论掉线还是主动登出，回到标题界面后都可以再尝试一次（是否真的登录由策略决定）。
        this.pendingTrigger = this.config.AutoLoginPolicy != AutoLoginPolicy.Disabled;
        this.titleAttempted = false;
        this.loggingIntoTarget = false;
        this.wasLoggedIn = false;
        Services.Log.Information($"[SubTimeRelogin] 检测到登出 (type={type}, code={code})，{(isDisconnect ? "掉线" : "主动登出")}，{(this.pendingTrigger ? "将按策略自动登录" : "自动登录已禁用")}");
    }

    private void RecordLoginTarget()
    {
        try
        {
            var name = Services.PlayerState.CharacterName;
            if (string.IsNullOrWhiteSpace(name)) return;

            var contentId = Services.PlayerState.ContentId;
            var home = Services.PlayerState.HomeWorld;
            var current = Services.PlayerState.CurrentWorld;

            var target = new LoginTarget
            {
                ContentId = contentId,
                CharacterName = name.Trim(),
                WorldId = home.RowId,
                WorldName = WorldNameResolver.Resolve(home.RowId),
                CurrentWorldId = current.RowId,
                RecordedAt = DateTime.Now,
            };

            if (!target.IsValid) return;

            var old = this.config.AutoLoginTarget;
            if (old is not null
                && old.ContentId == target.ContentId
                && old.WorldId == target.WorldId
                && old.CharacterName == target.CharacterName)
            {
                this.config.AutoLoginTarget = target;
                this.config.Save();
                return;
            }

            this.config.AutoLoginTarget = target;
            this.config.Save();
            Services.Log.Information($"[SubTimeRelogin] 已记住登录角色: {target.CharacterName}@{target.WorldName} (ContentId={contentId})");
        }
        catch (Exception ex)
        {
            Services.Log.Debug($"[SubTimeRelogin] 记录登录角色失败: {ex.Message}");
        }
    }

    private void Reset(string reason)
    {
        if (this.stage != Stage.Idle && !string.IsNullOrEmpty(reason))
            Services.Log.Debug($"[SubTimeRelogin] 自动登录重置: {reason}");
        this.stage = Stage.Idle;
        this.attemptCount = 0;
        this.loggingIntoTarget = false;
        this.nextAttemptAt = DateTime.MinValue;
        this.stageDeadline = DateTime.MaxValue;
        this.fallbackAt = DateTime.MaxValue;
        this.usedTitleButtonFallback = false;
    }

    /// <summary>由 Framework.Update 每秒驱动。</summary>
    public void Update()
    {
        var loggedIn = Services.ClientState.IsLoggedIn;

        // 玩家刚登录成功（手动选人或自动登录成功）：记下角色，清状态。
        if (loggedIn)
        {
            if (!this.wasLoggedIn)
                this.OnLogin();
            this.wasLoggedIn = true;
            if (this.stage != Stage.Idle)
                this.Reset("已登录");
            return;
        }

        // 从「已登录」变成「未登录」= 刚回到标题界面/角色选择（掉线、主动登出、首次进标题）。
        // 每次回到这里都允许再尝试一次自动登录，不再依赖事件先后顺序。
        if (this.wasLoggedIn)
        {
            this.wasLoggedIn = false;
            this.Reset("已登出");
            this.pendingTrigger = this.config.AutoLoginPolicy != AutoLoginPolicy.Disabled;
            this.titleAttempted = false;
        }

        if (this.stage == Stage.Idle)
        {
            this.TryStartFromTitle();
            return;
        }

        var now = DateTime.Now;

        // 出现「服务器繁忙，需要排队进行登录」时立刻停手：不点任何按钮、不再重试登录，
        // 让客户端自己排队；玩家喜欢的话可以手动取消排队。
        if (AgentHelper.IsQueueDialogShowing())
        {
            if (this.stage != Stage.Idle)
            {
                this.pendingTrigger = false;
                this.titleAttempted = true;
                this.Reset("出现排队提示，停止自动登录");
                Services.Log.Information("[SubTimeRelogin] 检测到排队提示，停止自动登录，等待客户端自行排队");
            }
            return;
        }

        // 运行途中改了策略也要生效：禁用就停；自动登录角色的流程也要重新过一遍策略。
        if (this.config.AutoLoginPolicy == AutoLoginPolicy.Disabled)
        {
            this.pendingTrigger = false;
            this.Reset("策略已禁用");
            return;
        }

        if (this.loggingIntoTarget && !this.EvaluatePolicy().Allowed)
        {
            this.pendingTrigger = false;
            this.Reset("策略不再允许自动登录");
            return;
        }

        if (now < this.nextAttemptAt) return;

        switch (this.stage)
        {
            case Stage.OpenCharacterSelect:
                this.TickOpenCharacterSelect(now);
                break;
            case Stage.WaitCharaSelect:
                this.TickWaitCharaSelect(now);
                break;
            case Stage.Learning:
                // 等玩家自己选人；选好后 ClientState.Login 会调用 OnLogin 并 Reset。
                // 到达角色选择界面后就停在这里，不再点任何东西（排队提示框等由玩家自己处理）。
                if (AgentHelper.IsAddonReady(TitleMenuAddon))
                    this.Reset("返回标题界面");
                break;
            case Stage.ResolveWorld:
                this.TickResolveWorld(now);
                break;
            case Stage.SelectCharacter:
                this.TickSelectCharacter(now);
                break;
            case Stage.ConfirmLogin:
                this.TickConfirmLogin(now);
                break;
        }
    }

    private void TryStartFromTitle()
    {
        if (!this.pendingTrigger) return;
        if (this.titleAttempted) return;
        if (DateTime.Now < this.nextAttemptAt) return;
        if (this.config.AutoLoginPolicy == AutoLoginPolicy.Disabled)
        {
            this.pendingTrigger = false;
            return;
        }

        if (Services.ClientState.IsLoggedIn) return;

        // 只在真正站在标题界面时触发，否则等下一轮（避免在加载过程中误判）。
        // 注意：这里不再自动点 Dialogue / SelectOk 等提示框——它们可能带有「取消登录」之类的按钮，乱点会打断玩家操作。
        if (!AgentHelper.IsAddonReady(TitleMenuAddon))
            return;

        var target = this.config.AutoLoginTarget;
        if (target is null || !target.IsValid)
        {
            // 首次运行：自动打开角色选择，等玩家手动选角色来学习目标。
            this.titleAttempted = true;
            this.pendingTrigger = false;
            this.loggingIntoTarget = false;
            this.stage = Stage.OpenCharacterSelect;
            this.attemptCount = 0;
            this.nextAttemptAt = DateTime.Now.AddMilliseconds(300);
            this.stageDeadline = DateTime.Now.AddSeconds(15);
            Services.Log.Information("[SubTimeRelogin] 尚未记录登录角色：打开角色选择界面，等待手动选择");
            return;
        }

        // 已记住角色：按策略判断。
        var (allowed, reason) = this.EvaluatePolicy();
        var onlyOpen = !allowed && this.ShouldOnlyOpenCharacterSelect();
        if (!allowed && !onlyOpen)
        {
            this.pendingTrigger = false;
            this.titleAttempted = true;
            Services.Log.Information($"[SubTimeRelogin] 不自动登录：{reason}");
            return;
        }

        this.titleAttempted = true;
        this.pendingTrigger = false;
        // 月卡有效（或策略为启用）：自动选中角色并登录进游戏。
        // 只有点卡：只打开角色选择界面（loggingIntoTarget=false → 到角色选择后进入 Learning 停下）。
        this.loggingIntoTarget = allowed;
        this.stage = Stage.OpenCharacterSelect;
        this.attemptCount = 0;
        this.nextAttemptAt = DateTime.Now.AddMilliseconds(300);
        this.stageDeadline = DateTime.Now.AddSeconds(15);
        Services.Log.Information(allowed
            ? $"[SubTimeRelogin] 准备自动登录 {target.CharacterName}@{target.WorldName}（{reason}）"
            : "[SubTimeRelogin] 只有点卡有剩余：只打开角色选择界面，不自动选角色");
    }

    private void TickOpenCharacterSelect(DateTime now)
    {
        if (SubscriptionReader.IsOnCharacterSelect() && AgentHelper.IsAddonReady(CharaSelectListMenu))
        {
            this.OnCharaSelectReached(now);
            return;
        }

        if (!AgentHelper.IsAddonReady(TitleMenuAddon))
        {
            if (now > this.stageDeadline)
                this.FailOrRetry("等待标题界面超时");
            return;
        }

        if (now > this.stageDeadline)
        {
            this.FailOrRetry("打开角色选择超时");
            return;
        }

        if (this.config.IgnoreLoginLock)
            AgentHelper.ClearTemporaryLock();

        this.attemptCount++;
        AgentHelper.OpenCharacterSelect();
        this.stage = Stage.WaitCharaSelect;
        this.nextAttemptAt = now.AddMilliseconds(600);
        this.stageDeadline = now.AddSeconds(12);
        this.usedTitleButtonFallback = false;
        this.fallbackAt = now.AddMilliseconds(1200);
    }

    private void OnCharaSelectReached(DateTime now)
    {
        if (this.loggingIntoTarget)
        {
            this.stage = Stage.ResolveWorld;
            this.nextAttemptAt = now.AddMilliseconds(250);
            this.stageDeadline = now.AddSeconds(20);
        }
        else
        {
            this.stage = Stage.Learning;
            this.attemptCount = 0;
        }
    }

    private void TickWaitCharaSelect(DateTime now)
    {
        if (SubscriptionReader.IsOnCharacterSelect() && AgentHelper.IsAddonReady(CharaSelectListMenu))
        {
            this.OnCharaSelectReached(now);
            return;
        }

        // 事件没把界面带进角色选择：改用点击标题界面的「开始游戏」按钮（_TitleMenu 按钮 id 4）。
        if (!this.usedTitleButtonFallback && now >= this.fallbackAt)
        {
            this.usedTitleButtonFallback = true;
            var title = AgentHelper.GetAddon(TitleMenuAddon);
            if (AgentHelper.IsAddonReady(title))
                AgentHelper.ClickButton(title, 4);
            this.fallbackAt = now.AddMilliseconds(1500);
            return;
        }

        if (now > this.stageDeadline)
            this.FailOrRetry("等待角色选择界面超时");
    }

    private void TickResolveWorld(DateTime now)
    {
        if (!SubscriptionReader.IsOnCharacterSelect())
        {
            this.stage = Stage.OpenCharacterSelect;
            this.nextAttemptAt = now.AddMilliseconds(500);
            this.stageDeadline = now.AddSeconds(15);
            return;
        }

        if (!AgentHelper.IsAddonReady(CharaSelectListMenu)) return;
        if (this.config.IgnoreLoginLock)
            AgentHelper.ClearTemporaryLock();

        this.recorder.CaptureOnFirstLogin();

        var target = this.config.AutoLoginTarget;
        if (target is null || !target.IsValid)
        {
            this.Reset("登录目标已失效");
            return;
        }

        var agent = AgentLobby.Instance();
        if (agent == null) return;

        var targetWorld = ResolveTargetWorld(target);

        if (agent->WorldId == targetWorld)
        {
            this.stage = Stage.SelectCharacter;
            this.nextAttemptAt = now.AddMilliseconds(250);
            this.stageDeadline = now.AddSeconds(20);
            return;
        }

        var worldIndex = SubscriptionReader.FindWorldIndexById(targetWorld);
        if (worldIndex < 0)
        {
            this.FailOrRetry("服务器不在当前大区列表");
            return;
        }

        AgentHelper.SelectWorldByIndex(worldIndex);
        this.nextAttemptAt = now.AddMilliseconds(500);
        this.stageDeadline = now.AddSeconds(15);
    }

    private static uint ResolveTargetWorld(LoginTarget target)
    {
        try
        {
            var agent = AgentLobby.Instance();
            if (agent != null && target.ContentId != 0)
            {
                var chars = agent->LobbyData.LobbyUIClient.CurrentDataCenterCharacters;
                for (var i = 0; i < chars.Count; i++)
                {
                    ref var e = ref chars[i];
                    if (e.ContentId != target.ContentId || e.DeletedFlag != 0) continue;

                    var traveling = e.LoginFlags == CharaSelectCharacterEntryLoginFlags.DCTraveling;
                    var world = traveling ? e.CurrentWorldId : e.HomeWorldId;
                    if (world == 0) world = e.CurrentWorldId;
                    if (world != 0) return world;
                }
            }
        }
        catch (Exception ex)
        {
            Services.Log.Debug($"[SubTimeRelogin] 解析目标服务器异常: {ex.Message}");
        }

        return target.WorldId;
    }

    private void TickSelectCharacter(DateTime now)
    {
        var target = this.config.AutoLoginTarget;
        var agent = AgentLobby.Instance();
        if (target is null || agent == null) return;

        var targetWorld = ResolveTargetWorld(target);
        if (agent->WorldId != targetWorld)
        {
            this.stage = Stage.ResolveWorld;
            this.nextAttemptAt = now.AddMilliseconds(250);
            return;
        }

        var index = -1;
        var entries = agent->LobbyData.CharaSelectEntries;
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i].Value;
            if (e == null) continue;

            if (target.ContentId != 0 && e->ContentId == target.ContentId)
            {
                index = i;
                break;
            }

            if (e->NameString == target.CharacterName)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            this.FailOrRetry("角色不在当前服务器列表");
            return;
        }

        AgentHelper.SelectCharacterByIndex(index);
        Services.Log.Information($"[SubTimeRelogin] 第 {this.attemptCount} 次尝试登录 {target.CharacterName}@{target.WorldName}（下标 {index}）");

        this.stage = Stage.ConfirmLogin;
        this.nextAttemptAt = now.AddMilliseconds(600);
        this.stageDeadline = now.AddSeconds(30);
    }

    private void TickConfirmLogin(DateTime now)
    {
        if (Services.ClientState.IsLoggedIn)
        {
            this.Reset("登录成功");
            return;
        }

        if (this.config.AutoConfirmLogin && !AgentHelper.IsQueueDialogShowing())
        {
            var yesno = AgentHelper.GetAddon(SelectYesnoAddon);
            if (AgentHelper.IsAddonReady(yesno) && AgentHelper.ClickYesIfLoginPrompt(yesno))
            {
                this.nextAttemptAt = now.AddMilliseconds(500);
                return;
            }

            var dialogue = AgentHelper.GetAddon(DialogueAddon);
            if (AgentHelper.IsAddonReady(dialogue))
            {
                // Dialogue 是通用弹框（内容不固定）：只有在确实是「正在登录/确认登录」的流程里才点它的确认按钮。
                // 取消登录、退出游戏之类的弹框不点，交回给玩家。
                var dialogueText = GetDialogueText(dialogue);
                if (!string.IsNullOrEmpty(dialogueText) && dialogueText.Contains("登录"))
                {
                    AgentHelper.ClickButton(dialogue, 4);
                    this.nextAttemptAt = now.AddMilliseconds(500);
                    return;
                }
            }
        }

        this.FailOrRetry("等待确认登录超时");
    }

    /// <summary>尽力读取 Dialogue 弹框的文字（只读诊断用，取不到返回空串）。</summary>
    private static string GetDialogueText(AtkUnitBase* dialogue)
    {
        try
        {
            if (dialogue == null) return string.Empty;
            var addon = (FFXIVClientStructs.FFXIV.Client.UI.AddonDialogue*)dialogue;
            var sb = new System.Text.StringBuilder();
            for (uint id = 1; id <= 8; id++)
            {
                var t = addon->GetTextNodeById(id);
                if (t == null) continue;
                var s = t->NodeText.ToString();
                if (!string.IsNullOrEmpty(s)) sb.Append(s).Append('\n');
            }
            return sb.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private void FailOrRetry(string reason)
    {
        Services.Log.Debug($"[SubTimeRelogin] 自动登录尝试失败: {reason}");

        if (!this.EvaluatePolicy().Allowed && !this.ShouldOnlyOpenCharacterSelect())
        {
            this.pendingTrigger = false;
            this.Reset("策略不再允许自动登录");
            return;
        }

        if (this.config.MaxLoginAttempts > 0 && this.attemptCount >= this.config.MaxLoginAttempts)
        {
            Services.Log.Warning("[SubTimeRelogin] 自动登录达到最大尝试次数，停止。");
            this.Reset("达到最大尝试次数");
            this.pendingTrigger = false;
            return;
        }

        this.attemptCount++;
        this.stage = Stage.OpenCharacterSelect;
        this.nextAttemptAt = DateTime.Now.AddSeconds(Math.Max(1, this.config.RetryIntervalSeconds));
        this.stageDeadline = DateTime.Now.AddSeconds(15);
    }

    public void Dispose()
    {
        if (this.disposed) return;
        this.disposed = true;

        Services.AddonLifecycle.UnregisterListener(this.OnTitleMenuSetup);
        Services.AddonLifecycle.UnregisterListener(this.OnCharaSelectSetup);
        Services.AddonLifecycle.UnregisterListener(this.OnDialogueSetup);
    }
}
