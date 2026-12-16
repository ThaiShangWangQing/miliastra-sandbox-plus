internal static class TrialRankValidation
{
    internal static void Check(byte[] root, ILookup<int, byte[]> sections, List<ValidationRow> rows)
    {
        const string title = "段位计分组的玩家数量";
        void Result(string status, string detail) => rows.Add(new("playtest", status, "6107", title, detail));

        // PCFLPJIEIKL.f25 -> FIPJLOELPIA.f2 -> GJDHIIAGEFI.
        var section = sections[25].SingleOrDefault();
        var rank = section == null ? null : Proto.Records(section, 2).SingleOrDefault();
        if (rank == null)
        {
            // 651102 returns immediately when the entire section is absent. If only its
            // child is absent it calls 468346, which installs a group with players 1..8.
            if (section == null) Result("unavailable", "关卡没有显式段位配置，本体沿用编辑会话中的计分组。");
            else Result("passed", "段位配置表内省略计分组。本体构造含玩家 1 至 8 的默认组，满足模式人数上限。");
            return;
        }
        // 208229 writes +0x2d as f1. 402666 maps it to GLNMIFCEOGI.+0x29.
        // 617106 copies it to the submission object's +0x19; 670864 tests this exact byte.
        if (Wire.Num(rank, 1) == 0)
        {
            Result("info", "本关段位计分组开关关闭，原生收集器跳过玩家数量核对。");
            return;
        }

        var teams = Proto.Records(rank, 501).ToArray();
        // This producer sums each List<int>.Count, including duplicate player numbers.
        int members = 0;
        foreach (var team in teams)
            foreach (var field in Proto.Fields(team).Where(field => field.Field == 501))
            {
                if (field.Body == null) { members++; continue; }
                for (int offset = 0; offset < field.Body.Length;)
                {
                    Proto.ReadUInt(field.Body, ref offset);
                    members++;
                }
            }
        string detail = $"{teams.Length} 个段位计分组共记录 {members} 项玩家成员。";
        var (source, groups) = TrialModeValidation.ReadMatchGroups(sections);
        int mode = TrialModeValidation.Mode(root);
        if (mode is not (0 or 1)) { Result("unavailable", detail + "未知玩法模式，无法确认要求人数。"); return; }
        int cap = TrialModeValidation.Limit(mode);
        if ((source is TrialModeValidation.GroupSource.MissingMatch or TrialModeValidation.GroupSource.Session) && members < cap)
        {
            Result("unavailable", detail + "关卡没有显式匹配分组，当前要求人数尚不能确定。");
            return;
        }
        int capacity = source == TrialModeValidation.GroupSource.Explicit ? TrialContentValidation.PlayerCapacity(groups) : cap;
        int required = Math.Max(0, Math.Min(capacity, cap));
        if (members >= required)
        {
            Result("passed", detail + $"{TrialModeValidation.ModeLabel(mode)}的人数要求为 {required} 人，计数足够。");
            return;
        }
        Result("unavailable", detail + $"{TrialModeValidation.ModeLabel(mode)}要求 {required} 人，成员总数不足。"
            + "同版两个游戏快照中的启用阈值均为创作者等级 5。达到门槛时原生会报 6107，本关存档未提供当前账号的创作者等级。");
    }
}
