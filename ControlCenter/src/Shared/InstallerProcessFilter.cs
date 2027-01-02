using System;
using System.Collections.Generic;

namespace QControl.Shared;

/// <summary>
/// 强制结束无响应的控制中心前，把「风扇恢复代理」从名单里挑出来（纯函数，便于单测）。
///
/// 为什么要有：代理与主程序是**同一个 exe**（`QControl.exe --fan-recovery-agent …`），
/// 按映像名强杀会把它一起杀掉 —— 而它正是风扇的兜底：主进程死掉时由它把风扇交回
/// EC 固件再自己退出。强杀时必须把它留下：先杀主进程，等代理完成交回自行退出；
/// 连它一起杀，风扇就会停在最后一次写入的转速上，直到新版启动才能恢复。
/// </summary>
public static class InstallerProcessFilter
{
    public const string AgentFlag = "--fan-recovery-agent";

    /// <summary>返回要强杀的 pid（主实例）；风扇恢复代理被跳过、留在原地完成交回。</summary>
    public static IReadOnlyList<int> KillTargets(IReadOnlyList<(int Pid, string? CommandLine)> processes)
    {
        var kill = new List<int>();
        foreach (var (pid, cmd) in processes)
        {
            if (cmd is not null && cmd.IndexOf(AgentFlag, StringComparison.Ordinal) >= 0) continue;
            kill.Add(pid);
        }
        return kill;
    }
}
