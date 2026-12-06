using System.Security.Cryptography;
using System.Text;

namespace QControl.Core.Security;

/// <summary>
/// 本地 HTTP 写入口的令牌：生成与定长比较。
///
/// 放在 Core 而不是 App，是为了能被单元测试覆盖 —— 这段只有几行，但判错的方向只有两种
/// （"该拒的放过去" 与 "该放的拒掉"），后者会让用户以为写接口坏了，两者都值得一条断言。
/// </summary>
public static class ApiToken
{
    /// <summary>令牌的字节数。32 字节随机 = 64 位十六进制，穷举不可行。</summary>
    public const int Bytes = 32;

    /// <summary>生成一个新令牌（小写十六进制）。</summary>
    public static string New() => Convert.ToHexString(RandomNumberGenerator.GetBytes(Bytes)).ToLowerInvariant();

    /// <summary>令牌字符串 → 字节（比较用）。</summary>
    public static byte[] ToBytes(string token) => Encoding.UTF8.GetBytes(token);

    /// <summary>
    /// 比对：长度相同且逐字节相等才算通过。
    ///
    /// ⚠️ 用定长时间比较（<see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>）：
    /// 这里是本机 loopback，计时攻击本来就不现实，但"顺手写成 == 再被人抄到别处"的代价太大。
    /// ⚠️ 十六进制大小写不敏感（令牌本身没有大小写语义，用户复制/转换工具可能改过大小写）。
    /// 两种输入长度不一致时直接拒 —— 长度不是秘密（固定 64 个字符）。
    /// </summary>
    public static bool Matches(byte[]? expected, string? given)
    {
        if (expected is null || expected.Length == 0) return false;
        if (string.IsNullOrWhiteSpace(given)) return false;

        // 只在长度对得上时做一次规整（给定值可能带大小写差异或首尾空白）
        var s = given.Trim();
        if (s.Length != expected.Length) return false;

        var bytes = Encoding.UTF8.GetBytes(s.ToLowerInvariant());
        var want = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(expected).ToLowerInvariant());
        return bytes.Length == want.Length && CryptographicOperations.FixedTimeEquals(bytes, want);
    }
}
