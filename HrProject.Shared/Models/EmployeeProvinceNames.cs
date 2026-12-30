namespace HrProject.Shared.Models;

public static class EmployeeProvinceNames
{
    public static string? EnglishKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(character =>
            !char.IsAsciiLetter(character) && !char.IsWhiteSpace(character) && character is not ('.' or '-' or '\u200B')))
            return null;

        var key = string.Concat(name.Where(char.IsAsciiLetter)).ToLowerInvariant();
        return key switch
        {
            "" => null,
            "buengkan" => "buogkan",
            "kamphangphet" => "kamphaengphet",
            "lopburi" => "loburi",
            "ratchabur" => "ratchaburi",
            "sukothai" => "sukhothai",
            _ => key
        };
    }
}
