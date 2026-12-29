using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SubTimeRelogin;

internal static class Program
{
    private static int failed;

    private static void Check(string name, bool ok)
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
        if (!ok) failed++;
    }

    private static int Main()
    {
        TestSubscriptionRecord();
        TestBestRecord();
        TestPlaytimeStore();
        TestFormat();
        TestAutoLoginPolicy();
        TestLoginTargetSerialization();
        TestRemainTextFormat();
        TestErrorCodeDialogText();
        Console.WriteLine(failed == 0 ? "ALL PASS" : $"{failed} FAILED");
        return failed == 0 ? 0 : 1;
    }

    private static void TestSubscriptionRecord()
    {
        var now = DateTime.Now;
        var r = new SubscriptionRecord
        {
            RecordedAt = now,
            MonthCardSeconds = 2 * 86400 + 3600,
            PointCardSeconds = 0,
        };

        Check("月卡有到期时间", r.MonthCardExpiry.HasValue);
        Check("点卡无到期时间", r.PointCardExpiry is null);
        Check("月卡到期 = 记录时间 + 秒数", Math.Abs((r.MonthCardExpiry!.Value - now.AddSeconds(2 * 86400 + 3600)).TotalMilliseconds) < 1);
        Check("月卡剩余约 2 天 1 小时", r.MonthCardRemaining is { } m && m > TimeSpan.FromDays(2) && m <= TimeSpan.FromDays(2) + TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        Check("点卡剩余为空", r.PointCardRemaining is null);
        Check("SameAs 相同", r.SameAs(r.MonthCardSeconds, r.PointCardSeconds));
        Check("SameAs 不同", !r.SameAs(1, 1));

        var expired = new SubscriptionRecord { RecordedAt = now.AddDays(-10), MonthCardSeconds = 100 };
        Check("过期月卡剩余归零", expired.MonthCardRemaining == TimeSpan.Zero);

        var zero = new SubscriptionRecord { RecordedAt = now, MonthCardSeconds = 0, PointCardSeconds = 0 };
        Check("零秒不产生到期时间", zero.MonthCardExpiry is null && zero.PointCardExpiry is null);
    }

    private static void TestBestRecord()
    {
        var cfg = new Configuration();
        var older = new SubscriptionRecord { RecordedAt = DateTime.Now.AddHours(-2), MonthCardSeconds = 10 };
        var newer = new SubscriptionRecord { RecordedAt = DateTime.Now.AddHours(-1), MonthCardSeconds = 20 };

        cfg.AccountRecord = older;
        cfg.Records[111] = newer;
        cfg.LastContentId = 111;
        Check("GetBestRecord 取最新（自身记录）", ReferenceEquals(cfg.GetBestRecord(), newer));

        cfg.LastContentId = 222;
        Check("GetBestRecord 取最新（其他记录）", ReferenceEquals(cfg.GetBestRecord(), newer));

        cfg.Records.Clear();
        cfg.AccountRecord = null;
        Check("GetBestRecord 无记录返回 null", cfg.GetBestRecord() is null);

        cfg.AccountRecord = new SubscriptionRecord { RecordedAt = DateTime.MinValue };
        Check("GetBestRecord 忽略未记录时间", cfg.GetBestRecord() is null);
    }

    private static void TestPlaytimeStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dlst_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PlaytimeStore(dir);
            store.StartSession();
            store.Tick();
            var s1 = store.GetSummary();
            Check("首次 tick 后本日游玩 > 0", s1.Today > TimeSpan.Zero);
            Check("昨日游玩为 0", s1.Yesterday == TimeSpan.Zero);
            Check("七日 >= 本日", s1.Last7Days >= s1.Today);
            store.EndSession();

            var json = File.ReadAllText(Path.Combine(dir, "PlaytimeData.v2.json"));
            Check("落盘为 Version 2", json.Contains("\"Version\": 2"));
            Check("落盘含 DailyTotals", json.Contains("DailyTotals"));
            Check("落盘含 ActiveSessions", json.Contains("ActiveSessions"));

            var reloaded = new PlaytimeStore(dir);
            Check("重新加载后本日游玩仍 > 0", reloaded.GetSummary().Today > TimeSpan.Zero);

            // 已有历史数据兼容性：读取旧格式存档样例
            var legacyDir = Path.Combine(dir, "legacy");
            Directory.CreateDirectory(legacyDir);
            var today = DateTime.Now.ToString("yyyyMMdd");
            var yesterday = DateTime.Now.AddDays(-1).ToString("yyyyMMdd");
            var old1 = DateTime.Now.AddDays(-3).ToString("yyyyMMdd");
            var ticks = TimeSpan.FromMinutes(30).Ticks;
            File.WriteAllText(Path.Combine(legacyDir, "PlaytimeData.v2.json"),
                "{\"Version\":2,\"DailyTotals\":{\"" + today + "\":" + ticks + ",\"" + yesterday + "\":" + ticks + ",\"" + old1 + "\":" + ticks + "},\"ActiveSessions\":{}}");
            var legacy = new PlaytimeStore(legacyDir).GetSummary();
            Check("今日 30 分", legacy.Today == TimeSpan.FromMinutes(30));
            Check("昨日 30 分", legacy.Yesterday == TimeSpan.FromMinutes(30));
            Check("七日 90 分", legacy.Last7Days == TimeSpan.FromMinutes(90));
            Check("总计 90 分", legacy.Total == TimeSpan.FromMinutes(90));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void TestFormat()
    {
        Check("格式 1 天 2 小时 3 分 4 秒",
            TimeFormat.FormatRemaining(new TimeSpan(1, 2, 3, 4)) == "1天2小时3分4秒");
        Check("格式 null -> 无", TimeFormat.FormatRemaining(null) == "无");
        Check("格式 负值 -> 归零", TimeFormat.FormatRemaining(TimeSpan.FromSeconds(-5)) == "0天0小时0分0秒");
    }

    private static void TestAutoLoginPolicy()
    {
        var now = DateTime.Now;
        var cfg = new Configuration();
        Check("默认策略 = 仅在有月卡时", cfg.AutoLoginPolicy == AutoLoginPolicy.MonthCardOnly);
        Check("默认策略枚举值仍为 2（兼容旧配置）", (int)AutoLoginPolicy.MonthCardOnly == 2);
        Check("默认无登录目标", cfg.AutoLoginTarget is null);

        var activeMonth = new SubscriptionRecord { RecordedAt = now.AddHours(-1), MonthCardSeconds = 5 * 86400 };
        var expiredMonth = new SubscriptionRecord { RecordedAt = now.AddDays(-10), MonthCardSeconds = 3600 };
        var pointOnly = new SubscriptionRecord { RecordedAt = now, MonthCardSeconds = 0, PointCardSeconds = 10 * 3600 };
        var expiredPointOnly = new SubscriptionRecord { RecordedAt = now.AddDays(-10), PointCardSeconds = 3600 };
        var both = new SubscriptionRecord { RecordedAt = now, MonthCardSeconds = 3600, PointCardSeconds = 10 * 3600 };
        var zero = new SubscriptionRecord { RecordedAt = now, MonthCardSeconds = 0, PointCardSeconds = 0 };

        Check("禁用：月卡有效也不登", !AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.Disabled, activeMonth, now));
        Check("启用：无记录也登", AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.Always, null, now));
        Check("启用：月卡过期也登", AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.Always, expiredMonth, now));

        // 月卡有效 → 直接登录进游戏
        Check("仅月卡：有效月卡 -> 登", AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.MonthCardOnly, activeMonth, now));
        Check("仅月卡：过期月卡 -> 不登", !AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.MonthCardOnly, expiredMonth, now));
        Check("仅月卡：只有点卡 -> 不直接登录进游戏", !AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.MonthCardOnly, pointOnly, now));
        Check("仅月卡：月卡点卡都有 -> 登", AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.MonthCardOnly, both, now));
        Check("仅月卡：都无剩余 -> 不登", !AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.MonthCardOnly, zero, now));
        Check("仅月卡：无记录 -> 不登", !AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.MonthCardOnly, null, now));
        Check("仅月卡：未记录时间 -> 不登", !AutoLoginPolicyEvaluator.ShouldAutoLogin(AutoLoginPolicy.MonthCardOnly, new SubscriptionRecord { MonthCardSeconds = 100 }, now));
        Check("旧配置里的策略值 2 仍表示默认策略（仅在有月卡时）", (AutoLoginPolicy)2 == AutoLoginPolicy.MonthCardOnly);

        // 月卡无剩余（点卡有剩余 / 记录过期 / 都无剩余 / 无记录）→ 都只自动打开角色选择界面刷新订阅、不选角色
        Check("仅月卡：只有点卡 -> 只打开角色选择界面", AutoLoginPolicyEvaluator.ShouldOpenCharacterSelectOnly(pointOnly, now));
        Check("仅月卡：点卡过期 -> 也打开角色选择界面（刷新订阅，避免死锁）", AutoLoginPolicyEvaluator.ShouldOpenCharacterSelectOnly(expiredPointOnly, now));
        Check("仅月卡：有效月卡 -> 不只打开界面（而是直接登录）", !AutoLoginPolicyEvaluator.ShouldOpenCharacterSelectOnly(activeMonth, now));
        Check("仅月卡：都无剩余 -> 也打开角色选择界面（刷新订阅）", AutoLoginPolicyEvaluator.ShouldOpenCharacterSelectOnly(zero, now));
        Check("仅月卡：无记录 -> 也打开角色选择界面（刷新订阅）", AutoLoginPolicyEvaluator.ShouldOpenCharacterSelectOnly(null, now));

        // 月卡判定（是否真的「有月卡」）
        Check("月卡：有效 -> true", AutoLoginPolicyEvaluator.HasActiveMonthCard(activeMonth, now));
        Check("月卡：过期 -> false", !AutoLoginPolicyEvaluator.HasActiveMonthCard(expiredMonth, now));
        Check("月卡：只有点卡 -> false", !AutoLoginPolicyEvaluator.HasActiveMonthCard(pointOnly, now));
        Check("月卡：无记录 -> false", !AutoLoginPolicyEvaluator.HasActiveMonthCard(null, now));
    }

    private static void TestLoginTargetSerialization()
    {
        var cfg = new Configuration();
        Check("LoginTarget 无角色名无效", !new LoginTarget { WorldId = 1, CharacterName = "" }.IsValid);
        Check("LoginTarget 无服务器无效", !new LoginTarget { WorldId = 0, CharacterName = "A" }.IsValid);
        Check("LoginTarget 合法", new LoginTarget { WorldId = 1, CharacterName = "A" }.IsValid);

        cfg.AutoLoginTarget = new LoginTarget
        {
            WorldId = 1042,
            WorldName = "测试服",
            CharacterName = "测试 角色",
            ContentId = 18014449514233561,
            CurrentWorldId = 1042,
            RecordedAt = new DateTime(2026, 12, 24, 19, 0, 0),
        };
        cfg.AutoLoginPolicy = AutoLoginPolicy.Always;

        var json = JsonSerializer.Serialize(cfg);
        var back = JsonSerializer.Deserialize<Configuration>(json)!;
        Check("配置往返：策略保留", back.AutoLoginPolicy == AutoLoginPolicy.Always);
        Check("配置往返：目标保留", back.AutoLoginTarget is { IsValid: true }
                                    && back.AutoLoginTarget.CharacterName == "测试 角色"
                                    && back.AutoLoginTarget.WorldId == 1042
                                    && back.AutoLoginTarget.ContentId == 18014449514233561
                                    && back.AutoLoginTarget.WorldName == "测试服"
                                    && back.AutoLoginTarget.CurrentWorldId == 1042);

        // 早期配置（没有这些字段）反序列化后应拿到默认策略
        var legacy = JsonSerializer.Deserialize<Configuration>("{\"Version\":1,\"ShowDtrEntry\":true}")!;
        Check("旧配置缺省策略 = 仅在有月卡时", legacy.AutoLoginPolicy == AutoLoginPolicy.MonthCardOnly);
        Check("旧配置缺省目标 = null", legacy.AutoLoginTarget is null);
    }

    private static void TestRemainTextFormat()
    {
        // 与国服客户端 _CharaSelectRemain 实际文本一致（全角空格分隔）；标签保留，只把「N分钟」换算掉
        Check("666 分钟 → 11小时6分",
            RemainTextFormat.FormatNative("剩余天数: 0天\u3000剩余时长: 666分钟") == "剩余天数: 0天\u3000剩余时长: 11小时6分");
        Check("只换分钟数、周围文字原样保留",
            RemainTextFormat.FormatNative("前缀 剩余时长: 666分钟 后缀") == "前缀 剩余时长: 11小时6分 后缀");
        Check("全角冒号",
            RemainTextFormat.FormatNative("剩余时长：666分钟") == "剩余时长：11小时6分");
        Check("冒号后无空格",
            RemainTextFormat.FormatNative("剩余时长:666分钟") == "剩余时长:11小时6分");
        Check("冒号后有空格",
            RemainTextFormat.FormatNative("剩余时长: 666分钟") == "剩余时长: 11小时6分");

        Check("1500 分 → 1天1小时", RemainTextFormat.FormatMinutes(1500) == "1天1小时");
        Check("1440 分 → 1天", RemainTextFormat.FormatMinutes(1440) == "1天");
        Check("60 分 → 1小时", RemainTextFormat.FormatMinutes(60) == "1小时");
        Check("59 分 → 59分", RemainTextFormat.FormatMinutes(59) == "59分");
        Check("1 分 → 1分", RemainTextFormat.FormatMinutes(1) == "1分");
        Check("0 分 → 0分", RemainTextFormat.FormatMinutes(0) == "0分");
        Check("负数 → 0分", RemainTextFormat.FormatMinutes(-5) == "0分");
        Check("40000 分 → 27天18小时40分", RemainTextFormat.FormatMinutes(40000) == "27天18小时40分");

        Check("没有「剩余时长」原样返回", RemainTextFormat.FormatNative("选择角色") == "选择角色");
        Check("空值原样返回", RemainTextFormat.FormatNative("") == "" && RemainTextFormat.FormatNative(null) == null);
        Check("非数字原样返回", RemainTextFormat.FormatNative("剩余时长: 很多分钟") == "剩余时长: 很多分钟");
        Check("单位不是分钟原样返回", RemainTextFormat.FormatNative("剩余时长: 666秒") == "剩余时长: 666秒");
        Check("格式已改过的文本幂等", RemainTextFormat.FormatNative("剩余天数: 0天\u3000剩余时长: 11小时6分") == "剩余天数: 0天\u3000剩余时长: 11小时6分");
    }

    private static void TestErrorCodeDialogText()
    {
        Check("90001 弹框 -> 点确认", ErrorCodeDialogText.IsErrorCodeDialog("发生错误 90001，请稍后再试。"));
        Check("90002 弹框 -> 点确认", ErrorCodeDialogText.IsErrorCodeDialog("与服务器断开连接 (90002)"));
        Check("90003 弹框 -> 点确认", ErrorCodeDialogText.IsErrorCodeDialog("错误码：90003"));
        Check("空文本 -> 不点", !ErrorCodeDialogText.IsErrorCodeDialog(""));
        Check("null -> 不点", !ErrorCodeDialogText.IsErrorCodeDialog(null));
        Check("排队提示 -> 不点", !ErrorCodeDialogText.IsErrorCodeDialog("当前服务器繁忙，需要排队进行登录，请耐心等待。"));
        Check("取消登录确认 -> 不点", !ErrorCodeDialogText.IsErrorCodeDialog("确定要取消登录吗？"));
        Check("其它错误码 -> 不点", !ErrorCodeDialogText.IsErrorCodeDialog("错误码 90004"));
        Check("带排队字样的 90002 -> 不点", !ErrorCodeDialogText.IsErrorCodeDialog("90002 服务器繁忙需要排队"));
    }
}
