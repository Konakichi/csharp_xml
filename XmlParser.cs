using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CsharpXml;

/// <summary>
/// タグの名前と値を保持するクラス（要件2: ITタグ用）
/// </summary>
public class Tag
{
    public required string Name { get; set; }
    public required string Value { get; set; }

    public override string ToString() => $"Name={Name}, Value={Value}";
}

/// <summary>
/// [A-Z]{3}[0-9]{5} タグ一つのフィールドエントリ（key/valueペア）。
/// 子要素なし: Key=""、子要素あり: Key=子要素のローカル名（プレフィックス除く）
/// </summary>
public record FieldEntry(string Key, string Value);

/// <summary>
/// [A-Z]{3}[0-9]{5} タグ一つを表す。
/// Entries には IDREF展開後のkey/valueペアをフラットに保持。値があるものだけ。
/// </summary>
public class FormField
{
    public required string TagName { get; set; }
    public List<FieldEntry> Entries { get; set; } = [];

    public override string ToString() => $"TagName={TagName}, Entries={Entries.Count}";
}

/// <summary>
/// セクション一つを表す。
/// セクションなし（HOE701等）の場合 Label = ""。
/// セクションあり（HOE702等）の場合 Label = "HOE702-1" 等の中間タグ名。
/// 同じラベルが複数存在する場合もある（HOE702-1が2回など）。
/// </summary>
public class FormSection
{
    public string Label { get; set; } = "";
    public List<FormField> Fields { get; set; } = [];
}

/// <summary>
/// [A-Z]{3}[0-9]{3} タグ（HOE701等）の1回の出現を表す。
/// Sections は出現順のリスト。
/// </summary>
public class FormOccurrence
{
    public List<FormSection> Sections { get; set; } = [];
}

public partial class XmlParser
{
    // XMLネームスペースを除いたローカル名を返すヘルパー
    private static string LocalName(XElement el) => el.Name.LocalName;

    // [A-Z]{3}[0-9]{5} パターン（フィールドタグ: RZA00020等）
    [GeneratedRegex(@"^[A-Z]{3}[0-9]{5}$")]
    private static partial Regex FieldTagPatternRegex();

    // [A-Z]{3}[0-9]{3} パターン（親タグ: HOE701等）
    [GeneratedRegex(@"^[A-Z]{3}[0-9]{3}$")]
    private static partial Regex ParentPatternRegex();

    // [A-Z]{3}[0-9]{3}-\d+ パターン（セクションラベル: HOE702-1等）
    [GeneratedRegex(@"^[A-Z]{3}[0-9]{3}-\d+$")]
    private static partial Regex SectionLabelPatternRegex();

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
                result[childName] = [.. grandChildren.Select(gc => new Tag
                {
                    Name = LocalName(gc),
                    Value = gc.Value
                })];
            }
        }

        return result;
    }

    /// <summary>
    /// IT配下のID属性マップを構築（IDREF解決用）。
    /// キー: ID属性の値（例: "ZEIMUSHO"）、値: そのXElement
    /// </summary>
    private static Dictionary<string, XElement> BuildIdMap(XDocument doc)
    {
        var itElement = doc.Descendants().FirstOrDefault(e => LocalName(e) == "IT");
        if (itElement == null) return [];
        return itElement.Descendants()
            .Where(e => e.Attribute("ID") != null)
            .ToDictionary(e => e.Attribute("ID")!.Value, e => e);
    }

    /// <summary>
    /// 要素のkey/valueエントリを構築する。
    /// 子要素なし → FieldEntry("", テキスト値)
    /// 子要素あり → FieldEntry(子要素のローカル名, 子要素のテキスト値) のリスト（値があるものだけ）
    /// </summary>
    private static List<FieldEntry> BuildEntries(XElement el)
    {
        var children = el.Elements().ToList();
        if (children.Count == 0)
        {
            var text = el.Value.Trim();
            return string.IsNullOrEmpty(text) ? [] : [new FieldEntry("", text)];
        }
        // [A-Z]{3}[0-9]{5} の子要素はコンテナなので除外（別途フラット収集される）
        // gen:era 等のリーフ系子要素のみを対象とする
        return [.. children
            .Where(c => !FieldTagPatternRegex().IsMatch(LocalName(c)))
            .Select(c => new FieldEntry(LocalName(c), c.Value.Trim()))
            .Where(e => !string.IsNullOrEmpty(e.Value))];
    }

    /// <summary>
    /// [A-Z]{3}[0-9]{5} 要素から FormField を構築する。
    /// IDREFあり: IT配下から参照先を解決して展開。
    /// IDREFなし: 自身のテキスト値または子要素を使用。
    /// 値がない場合は null を返す（保持しない）。
    /// </summary>
    private static FormField? BuildFormField(XElement el, Dictionary<string, XElement> idMap)
    {
        var idref = el.Attribute("IDREF")?.Value;
        List<FieldEntry> entries;

        if (idref != null)
        {
            // IDREF属性あり: IT配下から参照先を検索して展開
            if (!idMap.TryGetValue(idref, out var refEl)) return null;
            entries = BuildEntries(refEl);
        }
        else
        {
            // IDREF属性なし: 自身のテキスト値または子要素から構築
            entries = BuildEntries(el);
        }

        return entries.Count == 0 ? null : new FormField { TagName = LocalName(el), Entries = entries };
    }

    /// <summary>
    /// コンテナ要素内のすべての [A-Z]{3}[0-9]{5} 子孫をフラットに収集する。
    /// 値（エントリ）がないタグは除外。
    /// </summary>
    private static List<FormField> CollectFormFields(XElement container, Dictionary<string, XElement> idMap)
    {
        return [.. container.Descendants()
            .Where(e => FieldTagPatternRegex().IsMatch(LocalName(e)))
            .Select(e => BuildFormField(e, idMap))
            .OfType<FormField>()];
    }

    /// <summary>
    /// 要件3: [A-Z]{3}[0-9]{3} タグ（HOE701等）をすべて解析し、出現ごとの FormOccurrence を返す。
    ///
    /// データ構造:
    /// Dictionary&lt;string, List&lt;FormOccurrence&gt;&gt;
    ///   キー: タグ名（"HOE701" 等）
    ///   値: 出現順のリスト（HOE701が2回出現 → 2要素）
    ///     FormOccurrence.Sections: セクションのリスト
    ///       FormSection.Label: "" または "HOE702-1" 等（重複あり）
    ///       FormSection.Fields: [A-Z]{3}[0-9]{5} タグのフラットなリスト
    ///         FormField.TagName: タグ名（例: "RZA00020"）
    ///         FormField.Entries: key/valueペア
    ///           子要素なし: ("", テキスト値)
    ///           子要素あり: (子要素ローカル名, テキスト値)
    ///           IDREFあり: IT配下の参照先を展開して同様に構築
    /// </summary>
    public static Dictionary<string, List<FormOccurrence>> GetFormData(XDocument doc)
    {
        var idMap = BuildIdMap(doc);
        var result = new Dictionary<string, List<FormOccurrence>>();

        foreach (var parent in doc.Descendants().Where(e => ParentPatternRegex().IsMatch(LocalName(e))))
        {
            var occurrence = new FormOccurrence();
            var directChildren = parent.Elements().ToList();

            // 直下の子要素にセクションラベル（HOE702-1等）があるか判定
            if (directChildren.Any(c => SectionLabelPatternRegex().IsMatch(LocalName(c))))
            {
                // セクションあり（HOE702等）: 各直下子要素がセクションコンテナ
                foreach (var sectionEl in directChildren)
                {
                    occurrence.Sections.Add(new FormSection
                    {
                        Label = LocalName(sectionEl),
                        Fields = CollectFormFields(sectionEl, idMap)
                    });
                }
            }
            else
            {
                // セクションなし（HOE701等）: 全体を1つの無名セクション（Label=""）として扱う
                occurrence.Sections.Add(new FormSection
                {
                    Label = "",
                    Fields = CollectFormFields(parent, idMap)
                });
            }

            var parentName = LocalName(parent);
            if (!result.TryGetValue(parentName, out var list))
                result[parentName] = list = [];
            list.Add(occurrence);
        }

        return result;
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
        Console.WriteLine("=== 要件3: フォームデータ ===");
        foreach (var (formName, occurrences) in GetFormData(doc))
        {
            for (var i = 0; i < occurrences.Count; i++)
            {
                Console.WriteLine($"[{formName}] 出現{i + 1}回目");
                foreach (var section in occurrences[i].Sections)
                {
                    // セクションラベルあり（HOE702-1等）の場合は表示
                    if (!string.IsNullOrEmpty(section.Label))
                        Console.WriteLine($"  <{section.Label}>");

                    var indent = string.IsNullOrEmpty(section.Label) ? 2 : 4;
                    var pad = new string(' ', indent);

                    foreach (var field in section.Fields)
                    {
                        Console.WriteLine($"{pad}{field.TagName}");
                        foreach (var entry in field.Entries)
                        {
                            var keyPart = string.IsNullOrEmpty(entry.Key) ? "(値)" : entry.Key;
                            Console.WriteLine($"{pad}  {keyPart}: {entry.Value}");
                        }
                    }
                }
            }
        }
    }
}
