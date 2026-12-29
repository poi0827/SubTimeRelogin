using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace SubTimeRelogin;

/// <summary>插件入口。</summary>
public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/sublogin";

    private readonly WindowSystem windowSystem = new("SubTimeRelogin");
    private readonly Configuration config;
    private readonly SubscriptionRecorder recorder;
    private readonly AutoLoginController autoLogin;
    private readonly ConfigWindow configWindow;

    private DateTime lastSlowTick = DateTime.MinValue;
    private bool disposed;

    public string Name => "SubTimeRelogin";

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IClientState clientState,
        IPlayerState playerState,
        IAddonLifecycle addonLifecycle,
        IFramework framework,
        IDtrBar dtrBar,
        ICommandManager commandManager,
        IChatGui chatGui,
        IGameGui gameGui,
        IDataManager dataManager,
        ICondition condition,
        IPluginLog log)
    {
        Services.Initialize(
            pluginInterface, clientState, playerState, addonLifecycle, framework, dtrBar,
            commandManager, chatGui, gameGui, dataManager, condition, log);

        this.config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        this.config.Initialize(pluginInterface, log);

        var configDir = pluginInterface.GetPluginConfigDirectory();
        this.recorder = new SubscriptionRecorder(this.config, this.OpenConfigUi, configDir);
        this.autoLogin = new AutoLoginController(this.config, this.recorder);

        this.configWindow = new ConfigWindow(this.config, this.autoLogin, this.recorder, () => this.config.Save());
        this.windowSystem.AddWindow(this.configWindow);


        pluginInterface.UiBuilder.Draw += this.windowSystem.Draw;
        pluginInterface.UiBuilder.OpenConfigUi += this.OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi += this.OpenConfigUi;

        Services.ClientState.Login += this.OnLogin;
        Services.ClientState.Logout += this.OnLogout;
        Services.Framework.Update += this.OnFrameworkUpdate;
        Services.CommandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
        {
            HelpMessage = "打开 SubTimeRelogin 设置窗口（/sublogin record 立即读取订阅时间）",
        });

        this.recorder.StartPlaytime();
        Services.Log.Information("[SubTimeRelogin] 插件已加载");
    }

    private void OnLogin()
    {
        this.recorder.OnLogin(Services.PlayerState.ContentId);
        // 登录成功即记住当前角色：下次掉线/启动就默认登回这里。
        this.autoLogin.OnLogin();
    }

    private void OnLogout(int type, int code)
    {
        this.recorder.OnLogout();
        this.autoLogin.OnLogout(type, code);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = DateTime.Now;
        // 游玩时长每秒累计一次。
        if ((now - this.lastSlowTick).TotalSeconds >= 1)
        {
            this.lastSlowTick = now;
            try
            {
                this.recorder.TickPlaytime();
                this.recorder.Update();
                this.autoLogin.Update();
                this.recorder.RewriteNativeRemainText();
            }
            catch (Exception ex)
            {
                Services.Log.Debug($"[SubTimeRelogin] 周期任务异常: {ex.Message}");
            }
        }
    }

    private void OnCommand(string command, string arguments)
    {
        var args = arguments.Trim();
        if (args.Equals("record", StringComparison.OrdinalIgnoreCase))
        {
            var captured = this.recorder.Capture(0);
            Services.ChatGui.Print(captured
                ? $"[SubTimeRelogin] 已记录订阅时间：月卡 {SubscriptionRecorder.FormatRemaining(this.recorder.Current?.MonthCardRemaining)}，点卡 {SubscriptionRecorder.FormatRemaining(this.recorder.Current?.PointCardRemaining)}"
                : "[SubTimeRelogin] 读取订阅信息失败，请先进入角色选择界面。");
            return;
        }

        this.OpenConfigUi();
    }

    private void OpenConfigUi() => this.configWindow.IsOpen = true;

    public void Dispose()
    {
        if (this.disposed) return;
        this.disposed = true;

        Services.CommandManager.RemoveHandler(CommandName);
        Services.Framework.Update -= this.OnFrameworkUpdate;
        Services.ClientState.Login -= this.OnLogin;
        Services.ClientState.Logout -= this.OnLogout;

        Services.PluginInterface.UiBuilder.Draw -= this.windowSystem.Draw;
        Services.PluginInterface.UiBuilder.OpenConfigUi -= this.OpenConfigUi;
        Services.PluginInterface.UiBuilder.OpenMainUi -= this.OpenConfigUi;

        this.windowSystem.RemoveAllWindows();
        this.autoLogin.Dispose();
        this.recorder.Dispose();
        this.config.Save();
    }
}
