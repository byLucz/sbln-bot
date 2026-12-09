namespace sblngavnav6.TelegramExtensions.Core;

public sealed record TelegramWeatherHour(string Time, int Temp, int Pop, string IconCode);

public sealed record TelegramWeatherDay(string Label, int Min, int Max, int Pop, string IconCode);

public sealed record TelegramWeatherData(
    string Place,
    int Temp,
    int FeelsLike,
    int TempMin,
    int TempMax,
    string Description,
    string IconCode,
    string Wind,
    string? Gust,
    int Humidity,
    int PressureMm,
    int Clouds,
    string Visibility,
    string Sunrise,
    string Sunset,
    IReadOnlyList<TelegramWeatherHour> Hourly,
    IReadOnlyList<TelegramWeatherDay> Daily);

public sealed record TelegramWeatherResult(TelegramWeatherData? Data, string? Error)
{
    public bool Ok => Data is not null;

    public static TelegramWeatherResult Success(TelegramWeatherData data) => new(data, null);
    public static TelegramWeatherResult Failed(string error) => new(null, error);
}

public interface ITelegramWeatherSource
{
    Task<TelegramWeatherResult> GetAsync(string city, CancellationToken cancellationToken = default);
}
