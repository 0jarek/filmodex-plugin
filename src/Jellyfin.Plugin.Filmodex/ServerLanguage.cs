namespace Jellyfin.Plugin.Filmodex;

/// <summary>
/// Wybiera język tekstów, które pokazuje sam Jellyfin: opisu pluginu i zadania. Polski na serwerze ustawionym po polsku, inaczej angielski.
/// Ustawienie odczytuje za każdym razem, więc zmiana języka serwera działa od razu.
/// </summary>
public sealed class ServerLanguage(Func<string?> culture)
{
    public string Pick(string english, string polish)
        => culture()?.Split('-', '_')[0].Equals("pl", StringComparison.OrdinalIgnoreCase) == true ? polish : english;
}
