using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.Core.History;
using QControl.Core.Model;

namespace QControl.App;

internal static partial class PostHandlers
{
    /// <summary>
    /// 在资源管理器里打开日志目录（报障时把文件拖出来发人）。只开目录 / 选中文件，不删不改。
    /// 可选 body `{"select":"crash-xxx.log"}`：在目录里选中这份文件（崩溃现场行用），
    /// 只认目录下的纯文件名，带路径分隔符的一律当没传。
    /// </summary>
    private static ApiResponse AppLogOpen(AppState st, ApiRequest req)
    {
        try
        {
            var dir = st.LogDirectory;
            Directory.CreateDirectory(dir);

            string? select = null;
            if (TryBody(req, out var body, out _))
            {
                var name = body["select"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                if (!string.IsNullOrWhiteSpace(name)
                    && name.IndexOfAny(new[] { '\\', '/' }) < 0
                    && string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
                {
                    var full = Path.Combine(dir, name);
                    if (File.Exists(full)) select = full;
                }
            }

            // UseShellExecute：交给外壳按"目录 / 文件"处理，别自己拼 explorer.exe 参数
            if (select is not null)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{select}\"",
                    UseShellExecute = true,
                });
            }
            else
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
                {
                    UseShellExecute = true,
                });
            }
            return Ok(new JsonObject
            {
                ["ok"] = true,
                ["dir"] = dir,
                ["selected"] = select is null ? null : Path.GetFileName(select),
            });
        }
        catch (Exception e)
        {
            return Ok(new JsonObject { ["ok"] = false, ["error"] = "打开日志目录失败：" + e.Message });
        }
    }

    /// <summary>
    /// `POST /api/app/log/clear`：清日志，**可选**顺带清采集包 / 机型档案。
    ///
    /// `body: {"packs": false, "profiles": false}` —— 缺省 / 非 true 都只清日志
    /// （默认绝不能动采集包与档案）。
    /// 两者都比日志"重"：采集包是要发给作者的交付物，档案删掉就没有本机采出来的
    /// 温度/转速偏移了（要重启才回落内置档案）。
    /// </summary>
    private static ApiResponse LogClear(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var profiles = Flag(body, "profiles");
        var packs = Flag(body, "packs");
        return Ok(st.ClearLogs(profiles, packs));
    }

    /// <summary>body 里某个键是不是**明确的 true**（缺省 / 别的类型一律当 false）。</summary>
    private static bool Flag(JsonObject body, string key)
        => body[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// `POST /api/app/machine-report`：导出「机型适配报告」，或（`adopt:true`）做一次
    /// 「一键机型档案采集」—— 采一段时间的 EC 帧、自动标定偏移、**验证性能档/背光的写入**、
    /// 把档案写进本机用户档案目录。
    ///
    /// `body: {"save": true, "adopt": false, "probe": false, "seconds": 20, "observe": 0}`
    ///   · save=false   只把全文放进响应（界面复制到剪贴板用）；
    ///   · adopt=true   额外采样并把 `devices/&lt;id&gt;.json` 落到用户档案目录（默认 20 秒）；
    ///   · probe=true   额外做**写入验证**（性能档 APMD 与键盘背光，写后读回、写完恢复），
    ///                  默认 **false** —— 缺省值绝不能是"会往 EC 写"的那个（见下）；
    ///   · observe      观察原厂写命令的窗口（秒，0 = 不观察）：写验证之后暂停风扇曲线、
    ///                  高频只读抓原厂控制中心真实下发的 0xFB00 写命令。期间界面按"引导步骤"
    ///                  让用户在原厂里操作、每步点一次，程序按标记切窗把语义绑上并补 caps
    ///                  （见 `AdoptGuide`）；标记与逐段结论都会写进采集包的 observation 段；
    ///   · seconds      采样窗口（6~30 秒），只在 adopt 时有效。
    ///
    /// ⚠️ 2026-11-22 起**没有 `gfx` 字段了**：显卡模式程序验不了（切换要重启），原来靠
    ///    用户回答"原厂里有没有"来开 `caps.gfx_switch`，等于拿回答当证据 —— 现在按默认
    ///    能切处理（读数仍进包的 `gfx_probe` 段当佐证）。旧脚本多传一个 `gfx` 会被忽略。
    ///
    /// ⚠️ `probe` 缺省为 false 是刻意的：这条接口自称"只读采集"很久了，外部脚本/旧界面
    ///    都在用它。默认改成写会变成"我没点过任何东西，它自己动了硬件"。界面上的完整采集
    ///    会显式传 true（并且先弹一次确认）。
    /// ⚠️ 这是**慢**请求（报告 1~2 s + 采样 20 s + 写验证约 5 s），调用方必须放后台线程。
    ///    采到一半失败一律回 `ok:true` + 文本里的「采集说明」，让人仍然能提交拿到的那部分。
    /// </summary>
    private static ApiResponse ExportMachineReport(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // 只有明确写 false 才不落盘：坏 JSON / 缺字段都按"要存文件"处理（用户点的是导出）
        var save = !(body["save"] is JsonValue sv
                     && sv.TryGetValue<bool>(out var b) && !b);

        var adopt = body["adopt"] is JsonValue av && av.TryGetValue<bool>(out var ab) && ab;
        if (!adopt)
        {
            // ⚠️ 纯报告也要躲开采集窗口（2026-12-10 审查）：它同样按档案通读一遍 EC 读命令。
            //    采集的前提是"这段时间只有我们在动 EC"——一份并发的报告既会把外部读插进
            //    观察窗（原厂写命令的抓包因此对不上号），也会把 `0x0207` 发到未验证的机器上。
            //    这里不占 `_adoptBusy`（报告本身不改档案状态），只挡不抢。
            if (st.Adopting || st.Observing)
                return Conflict("采集/观察正在进行：这一轮结束前不出报告（约 40 秒；带引导时更久）");
            return Report(() => st.ExportMachineReport(save), save);
        }

        var probe = body["probe"] is JsonValue pv && pv.TryGetValue<bool>(out var pb) && pb;
        var seconds = (int)Math.Round(Num(body["seconds"]) ?? MachineAdopt.DefaultSeconds);
        var observe = (int)Math.Round(Num(body["observe"]) ?? 0);

        // 同一时刻只允许一轮采集：整条链的状态（引导会话、写窗口、风扇曲线、负载线程）
        // 都是进程级单例，重叠会互相踩 —— 详见 AppState.Adopting 的注释。
        // 界面那层也有一个 busy 标志，但那只挡界面自己；脚本并发打进来要靠这里。
        if (!st.BeginAdopt())
            return Conflict("已经在采集了：等这一轮跑完（约 40 秒；带引导时更久）再来");
        try
        {
            return Report(() => st.ExportMachineProfile(seconds, probe, observe), save);
        }
        finally
        {
            st.EndAdopt();
        }
    }

    /// <summary>
    /// 采集/报告失败必须**变成一条能读的答复**，不能把连接裸关掉。
    ///
    /// 2026-11-08 真机踩到：某个异常在这里被 `MiniHttpServer` 的 `catch (IOException)`
    /// 当成"客户端断线"吞掉 ⇒ 外面看到的只是 `curl: (52) Empty reply from server`，
    /// 日志里一个字都没有，只能靠猜。报告是用户报障时唯一能寄出来的东西，
    /// 它失败的时刻恰恰是最需要看到原因的时刻。
    /// </summary>
    private static ApiResponse Report(Func<JsonObject> run, bool save)
    {
        try
        {
            return Ok(run());
        }
        catch (Exception e)
        {
            return ApiResponse.Json(
                new JsonObject
                {
                    ["ok"] = false,
                    ["save"] = save,
                    ["error"] = "采集失败：" + e.GetType().Name + "：" + e.Message,
                    // 栈只给最后三帧：够定位，又不至于把 500 响应当日志用
                    ["where"] = string.Join(" ← ", (e.StackTrace ?? "")
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim()).Take(3)),
                }, 500);
        }
    }

    /// <summary>
    /// `POST /api/history/export`：把落盘的历史采样导出成 CSV。
    ///
    /// `body: {"path"?: "...", "from"?: &lt;unix 秒&gt;, "to"?: &lt;unix 秒&gt;}`，整包可空。
    /// 不带 path ⇒ 落在历史目录下 `qcontrol-history-yyyyMMdd-HHmmss.csv`（脚本 / 命令行用）。
    /// 导出的是**文件**而不是响应体：保留期最长 7 天、十几万行，塞进 JSON 谁都不好处理。
    ///
    /// ⚠️ 一行都没有时回 `ok:false` 而不是"成功导出 0 行"：后者会在用户的文档目录里
    ///    留下一个只有表头的文件，第二天他会以为数据丢了。
    /// </summary>
    private static ApiResponse HistoryExport(ApiRequest req)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        var from = Num(body["from"]);
        var to = Num(body["to"]);
        if (from is { } lo && to is { } hi && lo > hi) return BadRequest("from 必须早于 to");

        var path = Str(body["path"]);

        // ⚠️ 「自由选路径」只在**界面进程内**放行（另存为对话框由用户自己点、他自己担责）。
        //    HTTP 口本机任何进程都能打，而本进程是管理员 —— 拿它写任意路径等于
        //    把"以管理员身份覆写任意文件"直接敞开（2026-12-06 审查 S3）。
        //    命令行调用仍然可以导出，只是落点被限制在历史目录内。
        if (path is { Length: > 0 } && !req.InProcess && !WithinHistoryDir(path, out var why))
            return BadRequest(why);

        var r = HistoryStore.Export(path, from, to);

        return Ok(new JsonObject
        {
            ["ok"] = r.Ok,
            ["error"] = r.Ok ? null : r.Error,
            ["file"] = r.File,
            ["rows"] = r.Rows,
            ["bytes"] = r.Bytes,
            // from/to 只在有数据时才有意义；保留三位小数与 t 列同精度
            ["from"] = r.Ok ? Math.Round(r.From, 3) : null,
            ["to"] = r.Ok ? Math.Round(r.To, 3) : null,
        });
    }

    /// <summary>
    /// HTTP 调用的导出落点白名单：历史目录内 + `.csv`。只服务于 <see cref="HistoryExport"/> 的
    /// 非进程内分支 —— 界面的「另存为」走同一方法但带 <c>InProcess</c>，不受这条限制。
    /// </summary>
    private static bool WithinHistoryDir(string path, out string why)
    {
        why = "";
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e)
        {
            why = "导出路径不合法：" + e.Message;
            return false;
        }

        if (!full.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            why = "HTTP 导出只接受 .csv 文件（界面「导出」可在保存对话框里选任意位置）";
            return false;
        }

        string root;
        try
        {
            root = Path.GetFullPath(HistoryStore.Dir).TrimEnd(Path.DirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        }
        catch (Exception e)
        {
            why = "历史目录解析失败：" + e.Message;
            return false;
        }

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            why = $"HTTP 导出只能写到历史目录内（{HistoryStore.Dir}）。"
                  + "要选别的落点请用界面上的「导出 CSV」；命令行可省略 path 用默认文件名。";
            return false;
        }

        // 目录被换成 junction / 符号链接时，规范化后的路径仍"看起来在目录内"，
        // 实际写入会被重定向到别处 —— 这类重定向点一律拒绝。
        // ⚠️ 必须**逐级**查到目标本身（2026-12-07 审查 #4）：只查直接父目录会漏掉
        //   ① 目标文件已存在且本身是指向别处的链接；
        //   ② HistoryStore.Dir 与父目录之间还夹着子目录，其中某一级是联接点/符号链接。
        try
        {
            var rootNode = root.TrimEnd(Path.DirectorySeparatorChar);
            for (var node = full; node is { Length: > 0 }; node = Path.GetDirectoryName(node))
            {
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(node);
                }
                catch (FileNotFoundException) { /* 还不存在（链上未创建的一级），继续往上 */ continue; }
                catch (DirectoryNotFoundException) { continue; }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    why = "历史目录内出现链接 / 联接点，拒绝按它导出（" + node + "）";
                    return false;
                }

                if (string.Equals(node.TrimEnd(Path.DirectorySeparatorChar), rootNode,
                                  StringComparison.OrdinalIgnoreCase))
                    break;                       // 已经查到历史目录本身，到此为止
            }
        }
        catch (Exception e)
        {
            why = "检查导出目录失败：" + e.Message;
            return false;
        }

        return true;
    }
}
