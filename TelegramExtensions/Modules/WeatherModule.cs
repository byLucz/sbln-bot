using Microsoft.Extensions.DependencyInjection;
using sblngavnav6.TelegramExtensions.Core;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace sblngavnav6.TelegramExtensions.Modules;

public sealed class WeatherModule : TelegramModuleBase
{
    private static readonly Lazy<string> Template = new(() =>
        TelegramWidget.LoadTemplate("sblngavnav6.TelegramExtensions.WeatherWidget.html"));

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [Command("погода")]
    public async Task<bool> WeatherAsync()
    {
        var city = Context.Arguments.Trim();
        if (string.IsNullOrWhiteSpace(city))
        {
            await ReplyAsync("напиши город: погода Москва");
            return true;
        }

        var source = Context.Services.GetService<ITelegramWeatherSource>();
        if (source is null)
            return false;

        var result = await source.GetAsync(city, Context.CancellationToken).ConfigureAwait(false);
        if (!result.Ok || result.Data is null)
        {
            await ReplyAsync(result.Error ?? "сервис погоды недоступен");
            return true;
        }

        var chatData = BuildChatData(result.Data);
        return await TryReplyWidgetOrFallbackAsync(Template.Value, chatData).ConfigureAwait(false);
    }

    public static string BuildChatData(TelegramWeatherData data)
    {
        var placeLimit = 40;
        var descLimit = 36;
        var hourLimit = Math.Min(data.Hourly.Count, 8);
        var dayLimit = Math.Min(data.Daily.Count, 5);

        for (var step = 0; step < 16; step++)
        {
            var payload = new WeatherPayload(
                Truncate(data.Place, placeLimit),
                data.Temp,
                data.FeelsLike,
                data.TempMin,
                data.TempMax,
                Truncate(data.Description, descLimit),
                data.IconCode,
                data.Wind,
                data.Gust,
                data.Humidity,
                data.PressureMm,
                data.Clouds,
                data.Visibility,
                data.Sunrise,
                data.Sunset,
                hourLimit > 0 ? data.Hourly.Take(hourLimit).Select(h => new object[] { h.Time, h.Temp, h.Pop, h.IconCode }).ToArray() : null,
                dayLimit > 0 ? data.Daily.Take(dayLimit).Select(d => new object[] { d.Label, d.Min, d.Max, d.Pop, d.IconCode }).ToArray() : null);

            var json = JsonSerializer.Serialize(payload, JsonOptions);
            if (System.Text.Encoding.UTF8.GetByteCount(json) <= TelegramWidget.MaxDataBytes)
                return json;

            if (descLimit > 20) descLimit = 20;
            else if (placeLimit > 24) placeLimit = 24;
            else if (dayLimit > 3) dayLimit--;
            else if (hourLimit > 4) hourLimit -= 2;
            else if (dayLimit > 0) dayLimit--;
            else if (hourLimit > 0) hourLimit--;
            else
            {
                placeLimit = Math.Max(8, placeLimit - 4);
                descLimit = Math.Max(8, descLimit - 4);
            }
        }

        return JsonSerializer.Serialize(new WeatherPayload(
            Truncate(data.Place, 12),
            data.Temp,
            data.FeelsLike,
            data.TempMin,
            data.TempMax,
            Truncate(data.Description, 12),
            data.IconCode,
            data.Wind,
            null,
            data.Humidity,
            data.PressureMm,
            data.Clouds,
            data.Visibility,
            data.Sunrise,
            data.Sunset,
            null,
            null), JsonOptions);
    }

    private static string Truncate(string value, int maxLength)
        => string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    private sealed record WeatherPayload(
        [property: JsonPropertyName("p")] string Place,
        [property: JsonPropertyName("t")] int Temp,
        [property: JsonPropertyName("f")] int FeelsLike,
        [property: JsonPropertyName("mn")] int TempMin,
        [property: JsonPropertyName("mx")] int TempMax,
        [property: JsonPropertyName("d")] string Description,
        [property: JsonPropertyName("i")] string IconCode,
        [property: JsonPropertyName("w")] string Wind,
        [property: JsonPropertyName("g")] string? Gust,
        [property: JsonPropertyName("hu")] int Humidity,
        [property: JsonPropertyName("pr")] int PressureMm,
        [property: JsonPropertyName("cl")] int Clouds,
        [property: JsonPropertyName("vi")] string Visibility,
        [property: JsonPropertyName("sr")] string Sunrise,
        [property: JsonPropertyName("ss")] string Sunset,
        [property: JsonPropertyName("h")] object[][]? Hourly,
        [property: JsonPropertyName("dy")] object[][]? Daily);
}
