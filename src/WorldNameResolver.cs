using System;

namespace SubTimeRelogin;

/// <summary>服务器名解析：优先用游戏 World 表，查不到退回编号。</summary>
internal static class WorldNameResolver
{
    public static string Resolve(uint worldId)
    {
        if (worldId == 0) return string.Empty;

        try
        {
            var sheet = Services.DataManager.GetExcelSheet<Lumina.Excel.Sheets.World>();
            if (sheet != null)
            {
                var row = sheet.GetRowOrDefault(worldId);
                if (row is { } w)
                {
                    var name = w.Name.ToString();
                    if (!string.IsNullOrWhiteSpace(name)) return name;
                }
            }
        }
        catch
        {
            // 查表失败时退回编号，不影响主流程
        }

        return $"World#{worldId}";
    }
}
