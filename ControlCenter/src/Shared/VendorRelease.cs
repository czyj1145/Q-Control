using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace QControl.Shared;

/// <summary>
/// 卸载前要读的 Q-Control 配置：只关心原厂自启恢复需要的那几项。
///
/// 安装器是 net48（没带 System.Text.Json），主程序是 net10 —— 两边读同一份
/// `presets.vendor` / `presets.ui.osd_mode` 时不能各写一套解析，所以放这里共用。
/// </summary>
public sealed class VendorReleaseConfig
{
    /// <summary>配置里有没有读到这些段（文件不存在 / 坏 JSON 时为 false）。</summary>
    public bool Present { get; set; }

    /// <summary>Q-Control 之前是否关掉了原厂开机自启（`presets.vendor.block_autostart`）。</summary>
    public bool BlockAutostart { get; set; }

    /// <summary>抑制前记下的原厂 OSD 服务启动类型（`presets.vendor.service_start_type`）。</summary>
    public string ServiceStart { get; set; } = "auto";

    /// <summary>提示条归属（`presets.ui.osd_mode`）。</summary>
    public string? OsdMode { get; set; }

    private static readonly string[] ValidStarts = { "boot", "system", "auto", "demand", "disabled" };

    /// <summary>服务启动类型只认那五个值；读不出 / 不认识时回退 auto。</summary>
    public string EffectiveServiceStart()
        => Array.IndexOf(ValidStarts, ServiceStart) >= 0 ? ServiceStart : "auto";

    public static VendorReleaseConfig ReadFile(string path)
    {
        try { return FromModelJson(File.Exists(path) ? File.ReadAllText(path) : null); }
        catch { return new VendorReleaseConfig(); }
    }

    public static VendorReleaseConfig FromModelJson(string? json)
    {
        var cfg = new VendorReleaseConfig();
        if (string.IsNullOrWhiteSpace(json)) return cfg;

        try
        {
            var root = MiniJson.Parse(json!) as Dictionary<string, object?>;
            if (root is null) return cfg;

            cfg.Present = true;
            if (!root.TryGetValue("presets", out var p) || p is not Dictionary<string, object?> presets)
                return cfg;

            if (presets.TryGetValue("vendor", out var v) && v is Dictionary<string, object?> vendor)
            {
                if (vendor.TryGetValue("block_autostart", out var b) && b is bool block)
                    cfg.BlockAutostart = block;
                if (vendor.TryGetValue("service_start_type", out var s) && s is string start && start.Length > 0)
                    cfg.ServiceStart = start;
            }

            if (presets.TryGetValue("ui", out var u) && u is Dictionary<string, object?> ui
                && ui.TryGetValue("osd_mode", out var m) && m is string mode)
                cfg.OsdMode = mode;
        }
        catch
        {
            // 坏配置按默认恢复：宁可恢复成自动，也不能因为读不懂就什么都不做
        }
        return cfg;
    }

    /// <summary>
    /// 把配置文件里的 `presets.vendor.block_autostart` 改回 false（其余字节原样保留）。
    ///
    /// 为什么要改：卸载默认保留配置；不把这条清掉，用户以后重装 Q-Control 时
    /// 启动复核会按旧开关再次把原厂自启关掉，而他刚在卸载时看到原厂已经恢复。
    /// </summary>
    public static bool ClearBlockAutostartFile(string path)
    {
        string? tmp = null;
        try
        {
            if (!File.Exists(path)) return true;
            var text = File.ReadAllText(path);
            if (!FromModelJson(text).BlockAutostart) return true;
            if (!MiniJson.TryReplaceBool(text, "presets/vendor/block_autostart", false, out var next))
                return false;

            tmp = path + ".release.tmp";
            File.WriteAllText(tmp, next, new UTF8Encoding(false));
            try
            {
                File.Replace(tmp, path, null);
                tmp = null;
            }
            catch
            {
                var temp = tmp!;
                File.Copy(temp, path, true);
                File.Delete(temp);
                tmp = null;
            }
            return !FromModelJson(File.ReadAllText(path)).BlockAutostart;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tmp is not null)
            {
                try { File.Delete(tmp); } catch { /* 临时文件清不掉不影响卸载 */ }
            }
        }
    }
}

/// <summary>
/// 几十行的 JSON 读取器：只给 net48 的安装器读 model.json / 改一个布尔值用。
/// 同时记下布尔值的位置，改值时只替换那几个字节，不整份重排版。
/// </summary>
internal sealed class MiniJson
{
    private readonly string _s;
    private readonly Dictionary<string, (int Start, int End, bool Value)> _bools
        = new(StringComparer.Ordinal);
    private int _i;

    private MiniJson(string s) => _s = s;

    public static object? Parse(string s)
    {
        var p = new MiniJson(s);
        p.Ws();
        var root = p.Value("");
        p.Ws();
        if (p._i != s.Length) throw new FormatException("JSON 末尾有多余内容");
        return root;
    }

    public static bool TryReplaceBool(string json, string path, bool value, out string updated)
    {
        updated = json;
        var p = new MiniJson(json);
        p.Ws();
        p.Value("");
        p.Ws();
        if (p._i != json.Length) return false;
        if (!p._bools.TryGetValue(path, out var span)) return false;

        var lit = value ? "true" : "false";
        updated = json.Substring(0, span.Start) + lit + json.Substring(span.End);
        return true;
    }

    private void Ws()
    {
        while (_i < _s.Length && (char.IsWhiteSpace(_s[_i]) || _s[_i] == '\uFEFF')) _i++;
    }

    private char Peek => _i < _s.Length ? _s[_i] : '\0';

    private object? Value(string path)
    {
        Ws();
        if (_i >= _s.Length) throw new FormatException("JSON 提前结束");

        var c = _s[_i];
        if (c == '{') return Obj(path);
        if (c == '[') return Arr(path);
        if (c == '"') return Str();

        if (Peek == 't' && TryLiteral("true"))
        {
            _bools[path] = (_i - 4, _i, true);
            return true;
        }
        if (Peek == 'f' && TryLiteral("false"))
        {
            _bools[path] = (_i - 5, _i, false);
            return false;
        }
        if (Peek == 'n' && TryLiteral("null")) return null;
        return Num();
    }

    private bool TryLiteral(string lit)
    {
        if (_i + lit.Length > _s.Length
            || string.CompareOrdinal(_s, _i, lit, 0, lit.Length) != 0)
            return false;
        _i += lit.Length;
        return true;
    }

    private Dictionary<string, object?> Obj(string path)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        _i++;                                   // {
        Ws();
        if (Peek == '}') { _i++; return d; }

        while (true)
        {
            Ws();
            if (Peek != '"') throw new FormatException("JSON 键必须是字符串");
            var key = Str();
            Ws();
            if (Peek != ':') throw new FormatException("JSON 缺冒号");
            _i++;
            d[key] = Value(path.Length == 0 ? key : path + "/" + key);
            Ws();
            if (Peek == ',') { _i++; continue; }
            if (Peek == '}') { _i++; return d; }
            throw new FormatException("JSON 对象未闭合");
        }
    }

    private List<object?> Arr(string path)
    {
        var list = new List<object?>();
        _i++;                                   // [
        Ws();
        if (Peek == ']') { _i++; return list; }

        var index = 0;
        while (true)
        {
            list.Add(Value(path + "/" + index));
            index++;
            Ws();
            if (Peek == ',') { _i++; continue; }
            if (Peek == ']') { _i++; return list; }
            throw new FormatException("JSON 数组未闭合");
        }
    }

    private string Str()
    {
        _i++;                                   // 开引号
        var sb = new StringBuilder();
        while (_i < _s.Length)
        {
            var c = _s[_i++];
            if (c == '"') return sb.ToString();
            if (c != '\\') { sb.Append(c); continue; }
            if (_i >= _s.Length) break;

            var e = _s[_i++];
            switch (e)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (_i + 4 > _s.Length
                        || !ushort.TryParse(_s.Substring(_i, 4), NumberStyles.HexNumber,
                                            CultureInfo.InvariantCulture, out var code))
                        throw new FormatException("JSON 转义不完整");
                    sb.Append((char)code);
                    _i += 4;
                    break;
                default: throw new FormatException("JSON 不认识的转义");
            }
        }
        throw new FormatException("JSON 字符串未闭合");
    }

    private double Num()
    {
        var start = _i;
        while (_i < _s.Length && "+-0123456789.eE".IndexOf(_s[_i]) >= 0) _i++;
        if (_i == start) throw new FormatException("JSON 非法值");
        return double.Parse(_s.Substring(start, _i - start), CultureInfo.InvariantCulture);
    }
}
