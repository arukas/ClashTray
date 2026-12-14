using System.Text.Json;
using ClashTray.Core;

static IReadOnlyDictionary<string, int?> Parse(string text)
{
    using JsonDocument doc = JsonDocument.Parse(text);
    return MihomoDataParser.ParseGroupDelays(doc);
}
static int? One(string value) => Parse("{\"n\":" + value + "}")["n"];
static int? History(string entries) => One("{\"history\":[" + entries + "]}");
static bool InvalidRoots()
{
    try { MihomoDataParser.ParseGroupDelays(null!); return false; }
    catch (ArgumentNullException) { }
    foreach (string root in new[] { "false", "null", "1", "[]", "\"\"" })
    {
        try { Parse(root); return false; }
        catch (JsonException) { }
    }
    return new[] { "{}", "{\"delay\":1}", "{\"history\":false}", "{\"history\":[]}" }.All(v => One(v) is null);
}
static bool Limits()
{
    string key = new('x', 256);
    string fields = string.Join(',', Enumerable.Range(0, 1998).Select(i => $"\"{i}\":1"));
    var data = Parse($"{{\"{key}x\":2,\"{key}\":3,{fields},\"late\":4}}");
    return data.Count == 1999 && data[key] == 3 && !data.ContainsKey(key + 'x') && !data.ContainsKey("late");
}
static bool Mixed()
{
    string prefix = string.Concat(Enumerable.Repeat("null,{\"delay\":4},", 50000));
    var result = Parse("{\"x\":{\"history\":[" + prefix + "{\"delay\":7}]},\"y\":[],\"z\":0,\"w\":{\"history\":[false]}}" );
    return result.Count == 4 && result["x"] == 7 && result["y"] is null && result["z"] == 0 && result["w"] is null;
}
Func<bool>[] groups = [
    () => One("0") == 0 && One("23") == 23 && One("2147483647") == int.MaxValue,
    () => new[] { "-1", "1.1", "2147483648", "true", "null", "\"1\"", "[]" }.All(v => One(v) is null),
    () => History("{\"delay\":1},{\"delay\":0}") == 0 && History("null,{\"delay\":2147483647}") == int.MaxValue,
    () => new[] { "null", "[]", "4", "{}", "{\"delay\":-1}", "{\"delay\":2147483648}", "{\"delay\":\"3\"}" }.All(v => History("{\"delay\":9}," + v) is null),
    InvalidRoots,
    () => { var d = Parse("{\"A\":1,\"a\":2,\"A\":3,\"节点🌲\":0}"); return d.Count == 3 && d["A"] == 3 && d["a"] == 2 && d["节点🌲"] == 0; },
    Limits, Mixed
];
foreach (Func<bool> group in groups)
{
    try { Console.Write(group() ? '1' : '0'); }
    catch (Exception) { Console.Write('0'); }
}
