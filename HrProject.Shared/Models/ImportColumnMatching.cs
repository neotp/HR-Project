namespace HrProject.Shared.Models;

public static class ImportColumnMatching
{
    public static Dictionary<string,string> Match(IReadOnlyList<ImportFieldDto> fields,
        IReadOnlyDictionary<string,string> defaults, IEnumerable<KeyValuePair<string,string>> headers)
    {
        var actual=headers.ToList();
        return fields.ToDictionary(field=>field.Key,field=>
        {
            var expected=defaults.TryGetValue(field.Key,out var configured)?configured.Trim():field.Key;
            if(expected.Length==0)return "";
            var matches=actual.Where(h=>string.Equals(h.Value.Trim(),expected,StringComparison.OrdinalIgnoreCase)).ToList();
            // A duplicated configured header must be resolved manually, never guessed.
            if(matches.Count>0)return matches.Count==1?matches[0].Key:"";
            var standard=actual.Where(h=>string.Equals(h.Value.Trim(),field.Key,StringComparison.OrdinalIgnoreCase)).ToList();
            return standard.Count==1?standard[0].Key:"";
        });
    }

    public static IReadOnlyList<string> TemplateHeaders(IReadOnlyList<ImportFieldDto> fields,
        IReadOnlyDictionary<string,string> defaults) => fields
        .Select(field=>defaults.TryGetValue(field.Key,out var value)?value.Trim():field.Key)
        .Where(value=>value.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
