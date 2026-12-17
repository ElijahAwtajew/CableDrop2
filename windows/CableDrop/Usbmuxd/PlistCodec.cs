using System.IO;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CableDrop.Usbmuxd;

public static class PlistCodec
{
    private const string PlistHeader =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n";

    public static byte[] EncodeDictionary(IReadOnlyDictionary<string, object> dict)
    {
        var dictElem = BuildDictElement(dict);
        var plistElem = new XElement("plist", new XAttribute("version", "1.0"), dictElem);
        string xml = PlistHeader + plistElem.ToString(SaveOptions.DisableFormatting);
        return Encoding.UTF8.GetBytes(xml);
    }

    public static Dictionary<string, object?> DecodeDictionary(byte[] utf8Xml)
    {
        using var ms = new MemoryStream(utf8Xml);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null
        };
        using var reader = XmlReader.Create(ms, settings);
        var doc = XDocument.Load(reader);
        var rootDict = doc.Root?.Element("dict");
        if (rootDict is null)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        return ParseDictElement(rootDict);
    }

    private static XElement BuildDictElement(IReadOnlyDictionary<string, object> dict)
    {
        var elem = new XElement("dict");
        foreach (var kvp in dict)
        {
            elem.Add(new XElement("key", kvp.Key));
            elem.Add(BuildValueElement(kvp.Value));
        }
        return elem;
    }

    private static XElement BuildValueElement(object value) => value switch
    {
        string s => new XElement("string", s),
        int i => new XElement("integer", i.ToString(CultureInfo.InvariantCulture)),
        long l => new XElement("integer", l.ToString(CultureInfo.InvariantCulture)),
        uint u => new XElement("integer", u.ToString(CultureInfo.InvariantCulture)),
        ushort us => new XElement("integer", us.ToString(CultureInfo.InvariantCulture)),
        bool b => new XElement(b ? "true" : "false"),
        byte[] data => new XElement("data", Convert.ToBase64String(data)),
        IReadOnlyDictionary<string, object> nested => BuildDictElement(nested),
        _ => new XElement("string", value.ToString() ?? string.Empty)
    };

    private static Dictionary<string, object?> ParseDictElement(XElement dictElement)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var children = dictElement.Elements().ToList();
        for (int i = 0; i + 1 < children.Count; i += 2)
        {
            var keyElem = children[i];
            var valElem = children[i + 1];
            if (!string.Equals(keyElem.Name.LocalName, "key", StringComparison.Ordinal))
            {
                continue;
            }

            result[keyElem.Value] = ParseValueElement(valElem);
        }
        return result;
    }

    private static object? ParseValueElement(XElement elem) => elem.Name.LocalName switch
    {
        "string" => elem.Value,
        "integer" => long.TryParse(elem.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l) ? l : 0L,
        "real" => double.TryParse(elem.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0,
        "true" => true,
        "false" => false,
        "data" => Convert.FromBase64String(elem.Value.Trim()),
        "dict" => ParseDictElement(elem),
        "array" => elem.Elements().Select(ParseValueElement).ToList(),
        _ => elem.Value
    };

    public static string? GetString(Dictionary<string, object?> dict, string key)
    {
        return dict.TryGetValue(key, out var val) ? val as string : null;
    }

    public static long? GetLong(Dictionary<string, object?> dict, string key)
    {
        if (!dict.TryGetValue(key, out var val) || val is null)
        {
            return null;
        }

        return val switch
        {
            long l => l,
            int i => i,
            _ => null
        };
    }

    public static Dictionary<string, object?>? GetDict(Dictionary<string, object?> dict, string key)
    {
        return dict.TryGetValue(key, out var val) ? val as Dictionary<string, object?> : null;
    }
}
