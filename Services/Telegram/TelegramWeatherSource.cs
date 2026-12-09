using sblngavnav6.Commands;
using sblngavnav6.TelegramExtensions.Core;
using static sblngavnav6.Data.DataRoots;

namespace sblngavnav6.Services.Telegram
{
    internal sealed class TelegramWeatherSource : ITelegramWeatherSource
    {
        private const double MmPerHpa = 0.750062;
        private const int HoursAhead = 8;

        private static readonly string[] Winds = ["С", "СВ", "В", "ЮВ", "Ю", "ЮЗ", "З", "СЗ"];
        private static readonly string[] Days = ["вс", "пн", "вт", "ср", "чт", "пт", "сб"];

        private readonly WeatherClient _weather;

        public TelegramWeatherSource(WeatherClient weather)
        {
            _weather = weather;
        }

        public async Task<TelegramWeatherResult> GetAsync(string city, CancellationToken cancellationToken = default)
        {
            var result = await _weather.GetAsync(city, cancellationToken).ConfigureAwait(false);
            if (!result.Ok || result.Current is null)
                return TelegramWeatherResult.Failed(result.Error ?? "сервис погоды недоступен");

            var current = result.Current;
            var offset = Offset(current.Timezone);
            var condition = Condition(current.Weather);
            var windSpeed = current.Wind?.Speed ?? 0;
            var windDir = Direction(current.Wind?.Deg ?? 0);
            var gust = current.Wind?.Gust > 0 ? $"{current.Wind.Gust:0.#} м/с" : null;
            var visibility = current.Visibility >= 10000
                ? "больше 10 км"
                : $"{current.Visibility / 1000.0:0.#} км";

            var forecastOffset = Offset(result.Forecast?.City?.Timezone ?? current.Timezone);
            var slots = result.Forecast?.List;

            var hourly = slots is { Count: > 0 }
                ? slots.Take(HoursAhead)
                    .Select(slot => new TelegramWeatherHour(
                        Clock(slot.Dt, forecastOffset),
                        Round(slot.Main.Temp),
                        (int)Math.Round(slot.Pop * 100),
                        Condition(slot.Weather)?.Icon ?? condition?.Icon ?? "01d"))
                    .ToArray()
                : [];

            var daily = slots is { Count: > 0 }
                ? slots.GroupBy(slot => Local(slot.Dt, forecastOffset).Date)
                    .Take(5)
                    .Select(day =>
                    {
                        var groupSlots = day.ToList();
                        return new TelegramWeatherDay(
                            $"{Days[(int)day.Key.DayOfWeek]} {day.Key:dd.MM}",
                            Round(groupSlots.Min(s => s.Main.TempMin)),
                            Round(groupSlots.Max(s => s.Main.TempMax)),
                            (int)Math.Round(groupSlots.Max(s => s.Pop) * 100),
                            Dominant(groupSlots)?.Icon ?? condition?.Icon ?? "01d");
                    })
                    .ToArray()
                : [];

            var data = new TelegramWeatherData(
                Place(current.Name, current.Sys?.Country),
                Round(current.Main.Temp),
                Round(current.Main.FeelsLike),
                Round(current.Main.TempMin),
                Round(current.Main.TempMax),
                Describe(condition),
                condition?.Icon ?? "01d",
                $"{windSpeed:0.#} м/с {windDir}",
                gust,
                (int)Math.Round(current.Main.Humidity),
                (int)Math.Round(current.Main.Pressure * MmPerHpa),
                current.Clouds?.All ?? 0,
                visibility,
                Clock(current.Sys?.Sunrise ?? 0, offset),
                Clock(current.Sys?.Sunset ?? 0, offset),
                hourly,
                daily);

            return TelegramWeatherResult.Success(data);
        }

        private static int Round(double value) => (int)Math.Round(value);

        private static WeatherCondition Condition(List<WeatherCondition> conditions) =>
            conditions is { Count: > 0 } ? conditions[0] : null;

        private static WeatherCondition Dominant(List<WeatherSlot> slots) =>
            slots
                .Select(slot => Condition(slot.Weather))
                .Where(c => c is not null)
                .GroupBy(c => c.Icon is { Length: >= 2 } icon ? icon[..2] : "")
                .OrderByDescending(group => group.Count())
                .FirstOrDefault()?.First();

        private static string Describe(WeatherCondition condition)
        {
            var text = condition?.Description;
            return string.IsNullOrWhiteSpace(text) ? "неизвестно" : char.ToUpper(text[0]) + text[1..];
        }

        private static string Place(string city, string country)
        {
            var name = string.IsNullOrWhiteSpace(city) ? "город" : city;
            return string.IsNullOrWhiteSpace(country) ? name : $"{name}, {country}";
        }

        private static TimeSpan Offset(int seconds) => TimeSpan.FromSeconds(Math.Clamp(seconds, -50400, 50400));

        private static DateTimeOffset Local(long unix, TimeSpan offset) =>
            DateTimeOffset.FromUnixTimeSeconds(unix).ToOffset(offset);

        private static string Clock(long unix, TimeSpan offset) =>
            unix <= 0 ? "-" : Local(unix, offset).ToString("HH:mm");

        private static string Direction(double degrees) =>
            Winds[(int)Math.Round(((degrees % 360) + 360) % 360 / 45) % Winds.Length];
    }
}
