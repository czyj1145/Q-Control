using System.Diagnostics;
using System.Globalization;
using QControl.Core.Security;

namespace QControl.App.Http;

/// <summary>
/// 本地 HTTP 面的**写权限凭据**。
///
/// <para>
/// 为什么要有它：本进程以管理员身份常驻，而 `127.0.0.1:8765` 对本机任何进程都可达 ——
/// 一个普通权限的程序只要 POST 一下，就能借我们的令牌写 EC、写 MSR、重启机器。
/// 只挡浏览器（Host / Origin / 表单编码）关不上这扇门：那些检查管的是"页面能不能发"，
/// 管不了"本机进程能不能发"（2026-12-06 审查 S2 的残余面）。
/// </para>
///
/// <para>
/// 做法：启动时生成一个随机令牌，写进**本程序目录**下的 `.api-token-&lt;端口&gt;`，
/// 再用 icacls 把它收紧成「只有 SYSTEM 与 Administrators 能读写，本机其他用户一条权限都没有」。
/// 于是只有**已提权**的调用方拿得到令牌（普通权限进程连读都不许），写接口据此放行。
/// </para>
///
/// <para>
/// 为什么落点选程序目录而不是 `%ProgramData%\Q-Control`：那个目录为了日志/配置能被普通
/// 用户写，刻意授了 `Users:(OI)(CI)M` —— 令牌放在那里会被继承写权限，低权限进程直接
/// 改成自己的值，校验就成了摆设。程序目录在**安装版**里是 Program Files（Users 只读），
/// 在**绿色版**里是用户自己的解压目录（用户本来就能改那个 exe）—— 后者的信任级本来就
/// 小于"能改 exe"，令牌被替换不构成新增的提权面。
/// </para>
///
/// <para>
/// 边界（别放宽）：
/// <list type="bullet">
/// <item>只锁**会改变状态**的入口：所有 POST（退出除外，见下）与只读的 EC RAM 直读口；</item>
/// <item>`POST /api/app/quit` 豁免：它只能让本进程优雅退出（风扇交回固件），没有提权收益。
///   不豁免的话 `stop.cmd`、安装器的退出请求在普通用户下就失效了；</item>
/// <item>GET 一律不要求令牌：`/api/status`、`/api/guard` 这类排障口要能直接 curl / 浏览器打开；</item>
/// <item>拿不到令牌（写不进 / 收紧不了）⇒ **写接口一律拒绝**，并在日志里说明。
///   宁可让外部脚本失效，也不留"看起来锁了、实际谁都能调"的假象。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class ApiAuth
{
    private const string FilePrefix = ".api-token-";

    /// <summary>令牌本身（UTF-8 字节，用于定长比较）。null = 没有可用凭据，写接口全部拒绝。</summary>
    private readonly byte[]? _token;

    /// <summary>令牌文件路径（给人看的；null = 没写成功）。</summary>
    public string? FilePath { get; }

    /// <summary>为什么没有可用凭据（有凭据时为 null）。</summary>
    public string? Error { get; }

    private ApiAuth(byte[]? token, string? path, string? error)
    {
        _token = token;
        FilePath = path;
        Error = error;
    }

    /// <summary>能不能校验（false = 写接口会被拒，界面与 GET 不受影响）。</summary>
    public bool Ready => _token is not null;

    /// <summary>
    /// 生成一份新令牌并落盘。**每次启动都换**：旧令牌随之作废，磁盘上不会长期留一个有效凭据。
    /// </summary>
    public static ApiAuth Create(int port)
    {
        string path = "";
        try
        {
            // 文件名带端口：同目录里跑两个实例（不同端口）时互不覆盖
            path = Path.Combine(AppContext.BaseDirectory,
                                FilePrefix + port.ToString(CultureInfo.InvariantCulture));

            // ⚠️ 顺序不能反（2026-12-07）：程序目录下新建的文件默认继承 Users 的读权限，
            // 若先写令牌再起 icacls 收紧，那几十毫秒里低权限进程可以抢读明文令牌。
            // 所以先落一个**空文件**、把它收紧到仅 SYSTEM/管理员，确认 ACL 到位后才写令牌。
            //
            // ⚠️ 还要防"路径被预先换成链接 / 检查后被替换"（2026-12-09）：绿色版的程序目录
            //    是用户可写的，低权限进程可以先放一个指向系统文件的符号链接 / 联接点，或在
            //    检查与收紧之间把路径换掉。因此独占打开句柄后，收紧 ACL 与写令牌都只走这把
            //    句柄，并在两次动作前后用文件身份核对路径仍指向同一份普通文件。
            var existed = File.Exists(path);
            if (existed && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return RejectLink(path);

            FileStream stream;
            try
            {
                stream = new FileStream(path, existed ? FileMode.Open : FileMode.CreateNew,
                                        FileAccess.ReadWrite, FileShare.None);
            }
            catch (UnauthorizedAccessException) when (existed)
            {
                // 上一次留下的文件只有管理员可读：先破继承把全权授给管理员/系统，再打开
                if (!Harden(path, out var why))
                    throw new UnauthorizedAccessException("旧令牌文件无法接管（" + why + "）");
                stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }

            using (stream)
            {
                if (!FileIdentity.TryForHandle(stream.SafeFileHandle, out var ours, out var attrs)
                    || (attrs & FileIdentity.ReparsePoint) != 0)
                    return RejectLink(path);
                if (!FileIdentity.TryForPath(path, out var disk, out _) || !FileIdentity.Same(ours, disk))
                    return RejectReplaced(path, "打开期间");

                if (!Harden(path, out var why))
                    return new ApiAuth(null, path, "令牌文件没能收紧到仅管理员可读：" + why);

                if (!FileIdentity.TryForPath(path, out disk, out _) || !FileIdentity.Same(ours, disk))
                    return RejectReplaced(path, "收紧权限期间");

                var token = ApiToken.New();
                var bytes = ApiToken.ToBytes(token);
                stream.SetLength(0);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
                return new ApiAuth(bytes, path, null);
            }
        }
        catch (Exception e)
        {
            return new ApiAuth(null, path.Length > 0 ? path : null, "令牌写不进程序目录：" + e.Message);
        }
    }

    private static ApiAuth RejectLink(string path)
        => new(null, path,
            "令牌路径是符号链接 / 联接点，拒绝写入（" + path + "）。"
            + "请把程序移到只有管理员可写的目录（安装版默认就在 Program Files）。");

    private static ApiAuth RejectReplaced(string path, string when)
        => new(null, path,
            "令牌文件在" + when + "被替换，拒绝写入（" + path + "）。"
            + "请把程序移到只有管理员可写的目录（安装版默认就在 Program Files）。");

    /// <summary>
    /// 把文件的 ACL 换成「SYSTEM / Administrators 全控，其他用户无任何权限」。
    ///
    /// `/inheritance:r` 删掉从目录继承来的全部 ACE（程序目录默认给 Users 读，`%ProgramData%`
    /// 那份甚至给 Users 写），`/grant:r` 只留这两条。为什么是 F 而不是只读：下次启动要**重写**
    /// 这个文件（令牌每次换新），只读会让第二次启动直接写失败、写接口从此永久关闭。
    /// 给的是管理员与 SYSTEM 全控 —— 它们本来就能做任何事，不构成新增面；普通用户则一条都没有。
    /// 用 SID 而不是组名：换系统语言也不会对不上。
    /// </summary>
    private static bool Harden(string path, out string why)
    {
        why = "";
        try
        {
            var psi = new ProcessStartInfo("icacls.exe",
                $"\"{path}\" /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F /C /Q")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            // 不重定向输出：icacls 的输出很小，重定向反而要额外排空管道（Installer 踩过死锁）
            using var p = Process.Start(psi);
            if (p is null)
            {
                why = "起不了 icacls.exe";
                return false;
            }
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(); } catch { /* 已经退出 */ }
                why = "icacls 超时";
                return false;
            }
            if (p.ExitCode != 0)
            {
                why = "icacls 返回 " + p.ExitCode.ToString(CultureInfo.InvariantCulture);
                return false;
            }
            return true;
        }
        catch (Exception e)
        {
            why = e.GetType().Name + "：" + e.Message;
            return false;
        }
    }

    /// <summary>
    /// 这个请求要不要令牌。**只列"会改变状态或绕开常规通道"的入口** ——
    /// 见类注释里的边界；加新端点时先想清楚它能不能被低权限进程用来碰硬件。
    /// </summary>
    public static bool RequiresToken(string method, string path)
        => path == "/api/debug/ecram"                       // 直读 EC RAM（绕过 GMWMI 闸门）
           || path == "/api/debug/acpi"                     // 每次都往日志目录写一批文件（免令牌会被刷盘）
           || (method == "POST" && path != "/api/app/quit"); // 其余写操作；退出豁免

    /// <summary>请求头里带的凭据：`X-QC-Token: &lt;hex&gt;` 或 `Authorization: Bearer &lt;hex&gt;`。</summary>
    public static string? TokenOf(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.TryGetValue("X-QC-Token", out var direct) && direct.Length > 0) return direct.Trim();
        if (headers.TryGetValue("Authorization", out var auth)
            && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return auth[7..].Trim();
        return null;
    }

    /// <summary>凭据是否匹配（定长比较，见 <see cref="ApiToken.Matches"/>）。</summary>
    public bool Matches(string? given) => ApiToken.Matches(_token, given);

    /// <summary>拒绝时给调用方看的话：说清缺什么、去哪取，别把令牌本身回显出去。</summary>
    public string RejectHint(string path, string? given)
    {
        if (_token is null)
            return $"{path} 是写入口，需要本机管理员凭据；但这一份的令牌不可用（{Error}）。"
                   + "界面内的操作不受影响。";

        return given is null
            ? $"{path} 是写入口，需要管理员凭据：请求头带 X-QC-Token（值在程序目录的 "
              + $"{FilePrefix}<端口> 里，只有管理员能读）。只用界面时无需关心这一条。"
            : $"{path} 的管理员凭据不正确（令牌每次启动都会换新，请重新读取）。";
    }
}
