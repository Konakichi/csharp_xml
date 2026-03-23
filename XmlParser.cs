using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CsharpXml;

/// <summary>
/// タグの名前と値を保持するクラス
/// </summary>
public class Tag
{
    public required string Name { get; set; }
    public required string Value { get; set; }

    public override string ToString() => $"Name={Name}, Value={Value}";
}

/// <summary>
/// ^[A-Z]{3}[0-9]{5}$ にマッチするフォームタグと子要素を階層で保持するクラス。
/// [A-Z]{3}[0-9]{5}$ にマッチしない子要素（gen:era 等）もリーフとして Children に含む。
/// </summary>
public class FormTag
{
    public required string Name { get; set; }
    /// <summary>直接のテキスト値（子要素のテキストは含まない）</summary>
    public string Value { get; set; } = "";
    public List<FormTag> Children { get; set; } = [];
    /// <summary>兄弟要素内で同名タグが複数ある場合の出現順（1始まり）</summary>
    public int OccurrenceIndex { get; set; } = 1;

    public override string ToString() => $"Name={Name}, Value={Value}, Children={Children.Count}";
}

/// <summary>
/// ^[A-Z]{3}[0-9]{3}$ タグ（HOE701等）の1回の出現を表すクラス。
/// セクションなし（HOE701等）の場合 Sections のキーは ""。
/// セクションあり（HOE702等）の場合 Sections のキーは HOE702-1 等の中間タグ名。
/// </summary>
public class FormInstance
{
    public Dictionary<string, List<FormTag>> Sections { get; set; } = [];
}

public partial class XmlParser
{
    // XMLネームスペースを除いたローカル名でタグを検索するヘルパー
    private static string LocalName(XElement el) => el.Name.LocalName;

    // ^[A-Z]{3}[0-9]{5}$ パターン（コンパイル時生成）
    [GeneratedRegex(@"^[A-Z]{3}[0-9]{5}$")]
    private static partial Regex FormChildPatternRegex();

    // ^[A-Z]{3}[0-9]{3}$ パターン（コンパイル時生成）
    [GeneratedRegex(@"^[A-Z]{3}[0-9]{3}$")]
    private static partial Regex ParentPatternRegex();

    /// <summary>
    /// 要件1: ROOTタグ(DATA)配下1番目の要素名とVR属性値を取得する
    /// </summary>
    public static (string? ElementName, string? VrValue) GetFirstChildInfo(XDocument doc)
    {
        var firstChild = doc.Root?.Elements().FirstOrDefault();
        if (firstChild == null) return (null, null);
        return (LocalName(firstChild), firstChild.Attribute("VR")?.Value);
    }

    /// <summary>
    /// 要件2: ITタグの子要素をDictionary<string, List<Tag>>として取得する
    /// キー: ITの直接の子要素名
    /// 値:
    ///   - 子要素自身に子がない場合 → Listの[0]にその要素のTagを格納
    ///   - 子要素に子がある場合    → 各子要素のTagをListに格納
    /// </summary>
    public static Dictionary<string, List<Tag>> GetItChildren(XDocument doc)
    {
        var result = new Dictionary<string, List<Tag>>();

        var itElement = doc.Descendants()
            .FirstOrDefault(e => LocalName(e) == "IT");
        if (itElement == null) return result;

        foreach (var child in itElement.Elements())
        {
            var childName = LocalName(child);
            var grandChildren = child.Elements().ToList();

            if (grandChildren.Count == 0)
            {
                // 子要素がない場合: 自分自身の値をListの1番目に格納
                result[childName] = [new Tag { Name = childName, Value = child.Value }];
            }
            else
            {
                // 子要素がある場合: 各子要素をTagとして格納
                result[childName] = grandChildren.Select(gc => new Tag
                {
                    Name = LocalName(gc),
                    Value = gc.Value
                }).ToList();
            }
        }

        return result;
    }

    /// <summary>
    /// 要件3: ^[A-Z]{3}[0-9]{3}$ にマッチするタグ（HOE701, HOE702等）を
    /// 出現ごとに別々の FormInstance として取得する。
    ///
    /// - HOE701等（直下に [A-Z]{3}[0-9]{5}$ タグが来る場合）:
    ///     Sections[""] にタグリストを格納
    /// - HOE702等（直下に HOE702-1 等の中間タグが来る場合）:
    ///     Sections["HOE702-1"], Sections["HOE702-2"] のようにセクションごとに格納
    ///
    /// FormTag.Children には [A-Z]{3}[0-9]{5}$ 子タグだけでなく
    /// gen:era 等のパターン非マッチ子要素もリーフとして含む。
    /// </summary>
    public static Dictionary<string, List<FormInstance>> GetFormTagHierarchy(XDocument doc)
    {
        var result = new Dictionary<string, List<FormInstance>>();

        foreach (var parent in doc.Descendants().Where(e => ParentPatternRegex().IsMatch(LocalName(e))))
        {
            var instance = new FormInstance();

            foreach (var child in parent.Elements())
            {
                if (FormChildPatternRegex().IsMatch(LocalName(child)))
                {
                    // 直接 [A-Z]{3}[0-9]{5}$ タグが来る場合 → セクションなし("")
                    var tag = CreateFormTag(child);
                    if (tag != null)
                    {
                        if (!instance.Sections.TryGetValue("", out var defaultSection))
                            instance.Sections[""] = defaultSection = [];
                        defaultSection.Add(tag);
                    }
                }
                else
                {
                    // 中間タグ（HOE702-1 等）→ タグ名をセクションキーとして使用
                    var sectionName = LocalName(child);
                    instance.Sections[sectionName] = FindFormTagsInSection(child);
                }
            }

            var parentName = LocalName(parent);
            if (!result.TryGetValue(parentName, out var instances))
                result[parentName] = instances = [];
            instances.Add(instance);
        }

        return result;
    }

    /// <summary>
    /// 中間タグ（HOE702-1等）の下から [A-Z]{3}[0-9]{5}$ タグを直接探して返す。
    /// 非マッチの中間タグはスキップして再帰探索する。
    /// 値も子要素もないタグは除外する。
    /// </summary>
    private static List<FormTag> FindFormTagsInSection(XElement container)
    {
        var result = new List<FormTag>();
        foreach (var child in container.Elements())
        {
            if (FormChildPatternRegex().IsMatch(LocalName(child)))
            {
                var tag = CreateFormTag(child);
                if (tag != null) result.Add(tag);
            }
            else
                result.AddRange(FindFormTagsInSection(child)); // 中間タグをスキップ
        }
        AssignOccurrenceIndex(result);
        return result;
    }

    /// <summary>
    /// [A-Z]{3}[0-9]{5}$ 要素から FormTag を作成し、子要素を再帰的に構築する。
    /// 値も子要素もない場合は null を返す（保持しない）。
    /// </summary>
    private static FormTag? CreateFormTag(XElement el)
    {
        // 直接のテキスト値のみ取得（子要素のテキストは含まない）
        var directText = string.Concat(
            el.Nodes().OfType<XText>().Select(t => t.Value.Trim())
        ).Trim();

        var children = BuildFormTagChildren(el);

        // 値も子要素もない場合は保持しない
        if (string.IsNullOrEmpty(directText) && children.Count == 0)
            return null;

        return new FormTag
        {
            Name = LocalName(el),
            Value = directText,
            Children = children
        };
    }

    /// <summary>
    /// [A-Z]{3}[0-9]{5}$ タグの子要素を収集する。
    /// - 子が [A-Z]{3}[0-9]{5}$ にマッチ → FormTag として再帰的に構築（値も子もなければ除外）
    /// - 子が非マッチ（gen:era 等） → 値があればリーフ FormTag として追加
    /// </summary>
    private static List<FormTag> BuildFormTagChildren(XElement parent)
    {
        var result = new List<FormTag>();
        foreach (var child in parent.Elements())
        {
            if (FormChildPatternRegex().IsMatch(LocalName(child)))
            {
                var tag = CreateFormTag(child);
                if (tag != null) result.Add(tag);
            }
            else
            {
                // パターン非マッチの子要素（gen:era 等）は値があればリーフとして保持
                var value = child.Value.Trim();
                if (!string.IsNullOrEmpty(value))
                    result.Add(new FormTag { Name = LocalName(child), Value = value });
            }
        }
        AssignOccurrenceIndex(result);
        return result;
    }

    /// <summary>
    /// リスト内で同名タグが複数ある場合に OccurrenceIndex を 1始まりで付与する。
    /// 1つしかない場合は OccurrenceIndex = 1 のまま（デフォルト値）。
    /// </summary>
    private static void AssignOccurrenceIndex(List<FormTag> tags)
    {
        var counter = new Dictionary<string, int>();
        foreach (var tag in tags)
        {
            counter.TryGetValue(tag.Name, out var n);
            tag.OccurrenceIndex = ++n;
            counter[tag.Name] = n;
        }
    }

    public static void Main(string[] args)
    {
        var xmlPath = args.Length > 0 ? args[0] : "sample.xml";
        XDocument doc;
        try
        {
            doc = XDocument.Load(xmlPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"XMLの読み込みに失敗しました: {ex.Message}");
            return;
        }

        // ── 要件1 ───────────────────────────────────────────────────
        Console.WriteLine("=== 要件1: ROOT配下1番目の要素 ===");
        var (elementName, vrValue) = GetFirstChildInfo(doc);
        Console.WriteLine($"要素名: {elementName}, VR: {vrValue}");
        Console.WriteLine();

        // ── 要件2 ───────────────────────────────────────────────────
        Console.WriteLine("=== 要件2: ITタグの子要素 ===");
        foreach (var kvp in GetItChildren(doc))
        {
            Console.WriteLine($"[{kvp.Key}]");
            foreach (var tag in kvp.Value)
                Console.WriteLine($"  {tag}");
        }
        Console.WriteLine();

        // ── 要件3 ───────────────────────────────────────────────────
        Console.WriteLine("=== 要件3: フォームタグ階層 ===");
        foreach (var (formName, instances) in GetFormTagHierarchy(doc))
        {
            for (var i = 0; i < instances.Count; i++)
            {
                Console.WriteLine($"[{formName}] 出現{i + 1}回目");
                foreach (var (sectionName, tags) in instances[i].Sections)
                {
                    if (!string.IsNullOrEmpty(sectionName))
                        Console.WriteLine($"  <{sectionName}>");
                    PrintFormTags(tags, indent: string.IsNullOrEmpty(sectionName) ? 2 : 4);
                }
            }
        }
    }

    private static void PrintFormTags(List<FormTag> tags, int indent)
    {
        // 同名タグが複数あるものをインデックス表示するために重複名を収集
        var duplicateNames = tags
            .GroupBy(t => t.Name)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        var pad = new string(' ', indent);
        foreach (var tag in tags)
        {
            var idx = duplicateNames.Contains(tag.Name) ? $"[{tag.OccurrenceIndex}]" : "";
            var val = string.IsNullOrEmpty(tag.Value) ? "" : $" = {tag.Value}";
            Console.WriteLine($"{pad}{tag.Name}{idx}{val}");
            if (tag.Children.Count > 0)
                PrintFormTags(tag.Children, indent + 2);
        }
    }
}
