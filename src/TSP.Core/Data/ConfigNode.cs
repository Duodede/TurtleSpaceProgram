using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace TSP.Core.Data;

/// <summary>
/// KSP 风格的配置节点（<c>name { key = value ... }</c>）。部件 cfg 与载具 craft 文件共用。
///
/// 支持 <c>//</c> 行注释、<c>#</c> 行注释、同行的 <c>NAME {</c> / 下一行单独的 <c>{</c>、
/// 嵌套块与 <c>key = value</c>（值可带引号，允许空格）。
/// 不打算实现 KSP 的全部语法（@ 补丁、:HAS 条件等）；要加的时候只在这里扩展。
/// </summary>
public sealed class ConfigNode
{
    private readonly List<KeyValuePair<string, string>> _values = new();
    private readonly List<ConfigNode> _children = new();

    public ConfigNode(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public IReadOnlyList<ConfigNode> Children => _children;

    public IReadOnlyList<KeyValuePair<string, string>> Values => _values;

    public bool Has(string key) => Find(key) >= 0;

    public string? GetString(string key)
    {
        int index = Find(key);
        return index >= 0 ? _values[index].Value : null;
    }

    public string GetString(string key, string fallback) => GetString(key) ?? fallback;

    public double GetDouble(string key, double fallback = double.NaN)
    {
        string? text = GetString(key);
        if (text is null) return fallback;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : fallback;
    }

    public float GetFloat(string key, float fallback = float.NaN) => (float)GetDouble(key, fallback);

    public int GetInt(string key, int fallback = int.MinValue)
    {
        string? text = GetString(key);
        if (text is null) return fallback;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : fallback;
    }

    public bool GetBool(string key, bool fallback = false)
    {
        string? text = GetString(key);
        if (text is null) return fallback;
        if (bool.TryParse(text, out bool value)) return value;
        return text switch
        {
            "1" or "yes" or "on" => true,
            "0" or "no" or "off" => false,
            _ => fallback,
        };
    }

    public ConfigNode Set(string key, string value)
    {
        int index = Find(key);
        if (index >= 0)
            _values[index] = new KeyValuePair<string, string>(key, value);
        else
            _values.Add(new KeyValuePair<string, string>(key, value));
        return this;
    }

    public ConfigNode Set(string key, double value) =>
        Set(key, value.ToString("G17", CultureInfo.InvariantCulture));

    public ConfigNode Set(string key, int value) =>
        Set(key, value.ToString(CultureInfo.InvariantCulture));

    public ConfigNode Set(string key, bool value) => Set(key, value ? "true" : "false");

    public ConfigNode Add(ConfigNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        _children.Add(child);
        return this;
    }

    public ConfigNode? Child(string name)
    {
        foreach (ConfigNode child in _children)
            if (string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase))
                return child;
        return null;
    }

    public ConfigNode RequireChild(string name, string context) =>
        Child(name) ?? throw new InvalidDataException($"{context} 缺少 {name} 块。");

    public IEnumerable<ConfigNode> ChildrenNamed(string name)
    {
        foreach (ConfigNode child in _children)
            if (string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase))
                yield return child;
    }

    private int Find(string key)
    {
        for (int i = 0; i < _values.Count; i++)
            if (string.Equals(_values[i].Key, key, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    /// <summary>解析整段文本；返回的根节点 <see cref="Name" /> 为空，顶层块是它的子节点。</summary>
    public static ConfigNode Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var document = new ConfigNode(string.Empty);
        var stack = new Stack<ConfigNode>();
        stack.Push(document);
        string? pendingName = null;

        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int lineNumber = 0; lineNumber < lines.Length; lineNumber++)
        {
            string line = StripComments(lines[lineNumber]).Trim();
            if (line.Length == 0) continue;

            if (line == "{")
            {
                if (pendingName is null)
                    throw new InvalidDataException($"第 {lineNumber + 1} 行：孤立的 '{{'（前面没有块名）。");

                var node = new ConfigNode(pendingName);
                stack.Peek().Add(node);
                stack.Push(node);
                pendingName = null;
                continue;
            }

            if (line == "}")
            {
                if (stack.Count <= 1)
                    throw new InvalidDataException($"第 {lineNumber + 1} 行：多余的 '}}'。");
                stack.Pop();
                pendingName = null;
                continue;
            }

            int openBrace = line.IndexOf('{');
            if (openBrace >= 0)
            {
                string name = line[..openBrace].Trim();
                string trailing = line[(openBrace + 1)..].Trim();
                if (name.Length == 0)
                    throw new InvalidDataException($"第 {lineNumber + 1} 行：'{{' 前缺少块名。");
                if (trailing.Length > 0 && trailing != "}")
                    throw new InvalidDataException($"第 {lineNumber + 1} 行：左花括号后不支持跟内容（'{trailing}'）。");

                var node = new ConfigNode(name);
                stack.Peek().Add(node);
                stack.Push(node);
                if (trailing == "}")
                    stack.Pop();
                pendingName = null;
                continue;
            }

            int equals = line.IndexOf('=');
            if (equals >= 0)
            {
                if (pendingName is not null)
                    throw new InvalidDataException($"第 {lineNumber + 1} 行：块名 '{pendingName}' 后缺少 '{{'。");

                string key = line[..equals].Trim();
                string value = Unquote(line[(equals + 1)..].Trim());
                if (key.Length == 0)
                    throw new InvalidDataException($"第 {lineNumber + 1} 行：'=' 前缺少键名。");

                stack.Peek().Set(key, value);
                continue;
            }

            // 单独一行的块名（KSP 风格：块名与 '{' 分行）。
            if (pendingName is not null)
                throw new InvalidDataException($"第 {lineNumber + 1} 行：块名 '{pendingName}' 后缺少 '{{'。");
            pendingName = line;
        }

        if (stack.Count != 1)
            throw new InvalidDataException($"容器未闭合：还有 {stack.Count - 1} 个块没有 '}}'。");
        if (pendingName is not null)
            throw new InvalidDataException($"块名 '{pendingName}' 后缺少 '{{'。");

        return document;
    }

    public static ConfigNode LoadFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("配置路径不能为空。", nameof(path));
        return Parse(File.ReadAllText(path));
    }

    public static ConfigNode ParseSingle(string text)
    {
        ConfigNode document = Parse(text);
        if (document.Children.Count != 1)
            throw new InvalidDataException($"期望恰好一个顶层块，实际 {document.Children.Count} 个。");
        return document.Children[0];
    }

    public static ConfigNode LoadSingleFile(string path)
    {
        ConfigNode document = LoadFile(path);
        if (document.Children.Count != 1)
            throw new InvalidDataException($"文件 '{path}' 期望恰好一个顶层块，实际 {document.Children.Count} 个。");
        return document.Children[0];
    }

    public string ToText()
    {
        var builder = new StringBuilder();
        if (Name.Length > 0)
            Write(builder, 0);
        else
            foreach (ConfigNode child in _children)
                child.Write(builder, 0);
        return builder.ToString();
    }

    public void SaveFile(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, ToText());
    }

    private void Write(StringBuilder builder, int indent)
    {
        string pad = new(' ', indent * 4);
        if (Name.Length == 0)
        {
            foreach (ConfigNode child in _children)
                child.Write(builder, indent);
            return;
        }

        builder.Append(pad).AppendLine(Name);
        builder.Append(pad).AppendLine("{");
        foreach (KeyValuePair<string, string> pair in _values)
            builder.Append(pad).Append("    ").Append(pair.Key).Append(" = ").AppendLine(pair.Value);
        foreach (ConfigNode child in _children)
            child.Write(builder, indent + 1);
        builder.Append(pad).AppendLine("}");
    }

    private static string StripComments(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"') inQuotes = !inQuotes;
            if (inQuotes) continue;

            if (c == '#') return line[..i];
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') return line[..i];
        }

        return line;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1];
        return value;
    }
}
