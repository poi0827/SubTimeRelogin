using System;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace SubTimeRelogin;

/// <summary>
/// 直接对客户端 Agent / Addon 做操作的小工具。
/// </summary>
internal static unsafe class AgentHelper
{
    private const int LobbyDataOffset = 0x40;

    /// <summary>LobbyData.LobbyUIClient 在 AgentLobby 内的偏移（0x40 + 0x08）。</summary>
    public const int LobbyUIClientOffset = LobbyDataOffset + 0x08;

    public static AgentLobby* Lobby => AgentLobby.Instance();

    /// <summary>按名字取 AtkUnitBase 指针。</summary>
    public static AtkUnitBase* GetAddon(string name)
    {
        var address = Services.GetAddonAddress(name);
        return address == 0 ? null : (AtkUnitBase*)address;
    }

    /// <summary>
    /// 向登录 Agent 发送 UI 事件，等价于 AgentId.Lobby.SendEvent(...)。
    /// 登录界面用到的参数全部是 int。
    /// </summary>
    public static void SendLobbyEvent(ulong eventKind, params int[] args)
    {
        var agent = AgentLobby.Instance();
        if (agent == null)
            return;

        var argCount = args.Length;
        var values = stackalloc AtkValue[argCount == 0 ? 1 : argCount];
        for (var i = 0; i < argCount; i++)
        {
            values[i] = new AtkValue
            {
                Type = AtkValueType.Int,
                Int = args[i],
            };
        }

        var result = stackalloc AtkValue[1];
        agent->ReceiveEvent(result, values, (uint)argCount, eventKind);
    }

    /// <summary>点击「开始游戏」，进入角色选择。</summary>
    public static void OpenCharacterSelect() => SendLobbyEvent(0, 4);

    /// <summary>在角色选择界面切换服务器（index 为服务器列表下标）。</summary>
    public static void SelectWorldByIndex(int index) => SendLobbyEvent(0, 25, 0, index);

    /// <summary>在角色选择界面选中某个角色。</summary>
    public static void SelectCharacterByIndex(int index)
    {
        SendLobbyEvent(0, 21, index);
        SendLobbyEvent(3, 0);
    }

    public static bool IsAddonReady(AtkUnitBase* addon)
        => addon != null && addon->IsVisible && addon->IsFullyLoaded();

    public static bool IsAddonReady(string name) => IsAddonReady(GetAddon(name));

    /// <summary>
    /// 点击 Addon 内的按钮：取按钮自身注册的点击事件，转交给 Addon 处理。
    /// </summary>
    public static bool ClickButton(AtkUnitBase* addon, uint buttonId)
    {
        if (addon == null)
            return false;

        var button = addon->GetComponentButtonById(buttonId);
        if (button == null)
            return false;

        var ownerNode = button->AtkComponentBase.OwnerNode;
        if (ownerNode == null)
            return false;

        var evt = ownerNode->AtkResNode.AtkEventManager.Event;
        if (evt == null)
            return false;

        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt);
        return true;
    }

    /// <summary>把「请稍后再试」之类的登录临时锁清掉。</summary>
    public static void ClearTemporaryLock()
    {
        var agent = AgentLobby.Instance();
        if (agent != null && agent->TemporaryLocked)
            agent->TemporaryLocked = false;
    }

    /// <summary>只读检查：是否出现「服务器繁忙，需要排队进行登录」的提示框（不点任何按钮）。</summary>
    public static bool IsQueueDialogShowing()
    {
        try
        {
            var addon = GetAddon("SelectOk");
            if (addon == null || !addon->IsVisible || !IsFullyLoaded(addon))
                return false;

            var prompt = ((FFXIVClientStructs.FFXIV.Client.UI.AddonSelectOk*)addon)->PromptText;
            var text = prompt == null ? string.Empty : prompt->NodeText.ToString();
            return text.Contains("排队") || text.Contains("服务器繁忙");
        }
        catch
        {
            // 读不到就当作没有，绝不因为异常去点按钮
        }

        return false;
    }

    /// <summary>
    /// 读取 SelectYesno 弹框的提示文字（可能为多行 / 带占位符，取不到返回空串）。
    /// </summary>
    public static string GetYesnoPrompt(AtkUnitBase* addon)
    {
        if (addon == null || !addon->IsVisible || !IsFullyLoaded(addon))
            return string.Empty;

        try
        {
            var yesno = (FFXIVClientStructs.FFXIV.Client.UI.AddonSelectYesno*)addon;
            var text = yesno->PromptText;
            return text == null ? string.Empty : text->NodeText.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 点 SelectYesno 的「是」按钮：取 AddonSelectYesno.YesButton，走它自己的事件回调。
    /// 只用于「确认登录」的提示：弹框文字必须同时包含「登录」且不包含取消/退出/放弃之类的词，
    /// 其余确认框（例如「确定要取消登录吗？」）一律不点。
    /// </summary>
    public static bool ClickYesIfLoginPrompt(AtkUnitBase* addon)
    {
        var prompt = GetYesnoPrompt(addon);
        if (string.IsNullOrEmpty(prompt)) return false;
        if (!prompt.Contains("登录")) return false;

        foreach (var deny in new[] { "取消", "退出", "放弃", "注销", "断开", "返回标题" })
            if (prompt.Contains(deny)) return false;

        return ClickYes(addon);
    }

    /// <summary>
    /// 点 SelectYesno 的「是」按钮：取 AddonSelectYesno.YesButton，走它自己的事件回调。
    /// </summary>
    public static bool ClickYes(AtkUnitBase* addon)
    {
        if (addon == null || !addon->IsVisible || !IsFullyLoaded(addon))
            return false;

        var yesno = (FFXIVClientStructs.FFXIV.Client.UI.AddonSelectYesno*)addon;
        var button = yesno->YesButton;
        if (button == null)
            return false;

        return ClickComponent(button, addon);
    }

    public static AtkComponentButton* GetButton(AtkUnitBase* addon, uint id)
        => addon == null ? null : addon->GetComponentButtonById(id);

    /// <summary>按 AtkComponentButton 注册的事件回调触发一次点击。</summary>
    public static bool ClickComponent(AtkComponentButton* button, AtkUnitBase* addon)
    {
        if (button == null || addon == null)
            return false;

        var node = button->AtkComponentBase.OwnerNode;
        if (node == null)
            return false;

        var evt = node->AtkResNode.AtkEventManager.Event;
        if (evt == null)
            return false;

        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, null);
        return true;
    }

    private static bool IsFullyLoaded(AtkUnitBase* addon)
    {
        try
        {
            return addon != null && addon->IsFullyLoaded();
        }
        catch
        {
            return false;
        }
    }
}
